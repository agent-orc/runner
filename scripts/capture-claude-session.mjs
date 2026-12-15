import { spawn, spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { existsSync } from 'node:fs';
import { mkdir, mkdtemp, rename, rm, writeFile } from 'node:fs/promises';
import { homedir, tmpdir } from 'node:os';
import { delimiter, extname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';

const initFields = [
  'type', 'subtype', 'cwd', 'session_id', 'tools', 'model', 'permissionMode',
  'apiKeySource', 'claude_code_version', 'output_style', 'capabilities', 'uuid', 'user_message_uuids',
];
const personalData = /mcp__|<home>|sk-ant-|[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}|"(?:plugins|skills|mcp_servers)"\s*:|[A-Z]:[\\/]+Users[\\/]+|\/(?:home|Users)\//i;
const executable = resolveClaude();
const version = launch(spawnSync, ['--version'], { encoding: 'utf8', timeout: 8000 });
const auth = version.status === 0
  ? launch(spawnSync, ['auth', 'status'], { stdio: 'ignore', timeout: 8000 })
  : null;

if (auth?.status !== 0) {
  console.log('Skipped Claude fixture capture. A signed-in Claude Code CLI is required.');
} else {
  const fixtures = new URL('../tests/fixtures/claude/', import.meta.url);
  await mkdir(fixtures, { recursive: true });
  for (const scenario of ['steer', 'queue', 'interrupt']) {
    const frames = await capture(scenario);
    const header = {
      cli: 'claude',
      version: version.stdout.trim(),
      capturedAt: new Date().toISOString(),
      kind: 'recorded',
    };
    const transcript = [header, ...frames].map(value => JSON.stringify(value)).join('\n') + '\n';
    if (personalData.test(transcript)) {
      throw new Error(`The ${scenario} transcript still contains personal setup data.`);
    }
    const target = new URL(`${scenario}.recorded.jsonl`, fixtures);
    const pending = new URL(`.${scenario}.${randomUUID()}.tmp`, fixtures);
    try {
      await writeFile(pending, transcript);
      await rename(pending, target);
    } finally {
      await rm(pending, { force: true });
    }
    console.log(`Captured ${scenario} with ${header.version}`);
  }
}

function resolveClaude() {
  const override = process.env.CLAUDE_BIN;
  const windows = process.platform === 'win32';
  if (override && /[/\\]/.test(override)) return resolve(override);
  if (!windows) return override || 'claude';

  const name = override || 'claude';
  const candidates = extname(name) ? [name] : [`${name}.exe`, `${name}.cmd`, `${name}.bat`];
  for (const dir of (process.env.PATH ?? '').split(delimiter)) {
    for (const candidate of candidates) {
      const path = resolve(dir.replace(/^"|"$/g, ''), candidate);
      if (existsSync(path)) return path;
    }
  }
  return override || 'claude.exe';
}

function launch(start, args, options) {
  if (process.platform !== 'win32' || !/\.(cmd|bat)$/i.test(executable)) {
    return start(executable, args, options);
  }
  // The shim receives only fixed arguments. Prompts are written to stdin.
  const command = ['"%CAR_CAPTURE_CLAUDE_BIN%"', ...args.map(arg => `"${arg}"`)].join(' ');
  return start(process.env.ComSpec || 'cmd.exe', [
    '/d', '/v:off', '/s', '/c', `"${command}"`,
  ], {
    ...options,
    env: { ...process.env, CAR_CAPTURE_CLAUDE_BIN: executable },
    windowsVerbatimArguments: true,
  });
}

async function capture(scenario) {
  const cwd = await mkdtemp(join(tmpdir(), 'car-claude-capture-'));
  const child = launch(spawn, [
    '-p', '--input-format', 'stream-json', '--output-format', 'stream-json', '--verbose',
    '--tools', 'Bash', '--allowedTools', 'Bash(sleep *)',
  ], { cwd, stdio: ['pipe', 'pipe', 'ignore'] });
  const closed = new Promise(resolve => child.once('close', resolve));
  const output = createInterface({ input: child.stdout });
  const frames = [];
  const sessionIds = new Map();
  const first = randomUUID();
  const followUp = randomUUID();
  const interrupt = randomUUID();
  const seconds = scenario === 'interrupt' ? 15 : 5;
  const home = homedir();

  function record(dir, msg) {
    if (msg.type === 'rate_limit_event') return;
    if (msg.type === 'system' && msg.subtype === 'init') {
      msg = Object.fromEntries(initFields.map(key => [key, msg[key]]));
      msg.cwd = '<workspace>';
      msg.tools = Array.isArray(msg.tools)
        ? msg.tools.filter(tool => typeof tool === 'string' && !tool.startsWith('mcp__'))
        : undefined;
    }
    const redacted = JSON.parse(JSON.stringify(msg), (key, value) => {
      if (typeof value !== 'string') return value;
      if (key === 'session_id') {
        if (!sessionIds.has(value)) sessionIds.set(value, randomUUID());
        return sessionIds.get(value);
      }
      return value
        .replaceAll(cwd, '<workspace>')
        .replaceAll(cwd.replaceAll('\\', '/'), '<workspace>')
        .replaceAll(home, '<redacted>')
        .replaceAll(home.replaceAll('\\', '/'), '<redacted>')
        .replace(/[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}/gi, '<email>')
        .replace(/sk-ant-[\w-]+/g, '<redacted>');
    });
    frames.push({ dir, msg: redacted });
  }

  function send(msg) {
    record('in', msg);
    child.stdin.write(JSON.stringify(msg) + '\n');
  }

  function user(uuid, content, priority) {
    return { type: 'user', uuid, message: { role: 'user', content }, parent_tool_use_id: null, priority };
  }

  let injected = false;
  let sentDuringTool = false;
  let received = false;
  let results = 0;
  let injectTimer;
  let deadline;
  try {
    await new Promise((resolve, reject) => {
      child.once('error', reject);
      child.stdin.once('error', reject);
      closed.then(() => reject(new Error(`Claude exited before completing ${scenario}.`)));
      deadline = setTimeout(() => reject(new Error(`Timed out capturing ${scenario}.`)), 90000);
      output.on('line', line => {
        let msg;
        try { msg = JSON.parse(line); } catch { return; }
        if (typeof msg?.type !== 'string') return;
        record('out', msg);
        if (!injected && msg.type === 'assistant' && Array.isArray(msg.message?.content)
            && msg.message.content.some(part => part.type === 'tool_use' && part.name === 'Bash'
              && part.input?.command === `sleep ${seconds}`)) {
          injected = true;
          injectTimer = setTimeout(() => {
            sentDuringTool = true;
            if (scenario === 'interrupt') {
              send({ type: 'control_request', request_id: interrupt, request: { subtype: 'interrupt' } });
            } else {
              send(user(followUp, 'Include CARFOLLOWUP in the reply.', scenario === 'steer' ? 'next' : 'later'));
            }
          }, 200);
        }
        if (msg.type === 'control_response' && msg.response?.request_id === interrupt) {
          received = msg.response.subtype === 'success' && Array.isArray(msg.response.response?.still_queued);
          if (!received) reject(new Error('Claude did not send an interrupt receipt.'));
        }
        if (msg.type === 'result') {
          results++;
          const delivered = Array.isArray(msg.user_message_uuids) && msg.user_message_uuids.includes(followUp);
          if (!sentDuringTool || (scenario === 'steer' && !delivered)
              || (scenario === 'queue' && results === 1 && delivered)) {
            reject(new Error(`Claude returned an unexpected result for ${scenario}.`));
          }
          if (scenario === 'queue' && results > 1 && delivered) resolve();
        }
        if ((scenario === 'interrupt' && received && results > 0)
          || (scenario === 'steer' && results === 1)) resolve();
      });
      send(user(first, `Use Bash to run exactly sleep ${seconds}, then reply with DONE.`));
    });
    return frames;
  } finally {
    clearTimeout(injectTimer);
    clearTimeout(deadline);
    output.close();
    child.stdin.end();
    child.kill();
    await closed;
    try {
      await rm(cwd, { force: true, recursive: true, maxRetries: 5 });
    } catch (error) {
      if (error.code !== 'EBUSY') throw error;
      console.warn('Claude still holds the temporary capture directory open.');
    }
  }
}
