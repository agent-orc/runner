import { spawn, spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { homedir, tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';

const version = spawnSync('claude', ['--version'], { encoding: 'utf8', timeout: 8000 });
const auth = version.status === 0
  ? spawnSync('claude', ['auth', 'status'], { stdio: 'ignore', timeout: 8000 })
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
    await writeFile(new URL(`${scenario}.recorded.jsonl`, fixtures),
      [header, ...frames].map(value => JSON.stringify(value)).join('\n') + '\n');
    console.log(`Captured ${scenario} with ${header.version}`);
  }
}

async function capture(scenario) {
  const cwd = await mkdtemp(join(tmpdir(), 'car-claude-capture-'));
  const child = spawn('claude', [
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

  function record(dir, msg) {
    const redacted = JSON.parse(JSON.stringify(msg), (key, value) => {
      if (typeof value !== 'string') return value;
      if (key === 'session_id') {
        if (!sessionIds.has(value)) sessionIds.set(value, randomUUID());
        return sessionIds.get(value);
      }
      return value
        .replaceAll(homedir(), '<home>')
        .replaceAll(homedir().replaceAll('\\', '/'), '<home>')
        .replaceAll(cwd, '<workspace>')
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
          const delivered = msg.user_message_uuids?.includes(followUp) ?? false;
          if (!sentDuringTool || (scenario === 'steer' && !delivered)
              || (scenario === 'queue' && (results === 1 ? delivered || !msg.queued_turn_count : !delivered))) {
            reject(new Error(`Claude returned an unexpected result for ${scenario}.`));
          }
        }
        if ((scenario === 'interrupt' && received && results > 0)
          || (scenario === 'steer' && results === 1)
          || (scenario === 'queue' && results === 2)) resolve();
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
    await rm(cwd, { force: true, recursive: true });
  }
}
