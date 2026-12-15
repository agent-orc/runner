#!/usr/bin/env python3
"""Capture a Codex app-server steer during a slow command."""

import argparse
import datetime
import json
import os
import queue
import re
import shutil
import subprocess
import tempfile
import threading
from pathlib import Path


CLIENT = {'name': 'coding-agent-runner', 'version': '1.0.0'}
COMMAND = 'Start-Sleep -Seconds 5' if os.name == 'nt' else 'sleep 5'
PROMPT = f'Use the terminal exec_command tool to execute {COMMAND} now, wait for the command to finish, then reply DONE.'
STEER = 'After the command finishes, include CARSTEER in your final answer.'
NOTIFICATIONS = {
    'turn/started', 'turn/completed', 'item/started', 'item/completed',
    'item/agentMessage/delta', 'item/commandExecution/outputDelta',
    'item/reasoning/summaryTextDelta', 'item/reasoning/textDelta',
    'thread/tokenUsage/updated', 'error',
}


def redact(value, workspace):
    if isinstance(value, dict):
        return {key: redact(item, workspace) for key, item in value.items()}
    if isinstance(value, list):
        return [redact(item, workspace) for item in value]
    if isinstance(value, str):
        for path, replacement in ((workspace, '/workspace'), (str(Path.home()), '/home/redacted')):
            value = value.replace(path, replacement).replace(path.replace('\\', '/'), replacement)
        value = re.sub(r'[\w.+-]+@[\w.-]+\.[a-zA-Z]{2,}', '<redacted-email>', value)
        return re.sub(r'\b(?:sk-[\w-]{20,}|eyJ[\w.-]{20,})\b', '<redacted-token>', value)
    return value


def capture(codex, workspace):
    transcript = []
    process = subprocess.Popen([codex, 'app-server', '-c', 'sandbox_mode="danger-full-access"',
                                '-c', 'approval_policy="never"'], cwd=workspace, stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, encoding='utf-8')
    lines = queue.Queue()

    def read():
        try:
            for line in process.stdout:
                lines.put(line)
        finally:
            lines.put(None)

    reader = threading.Thread(target=read, daemon=True)
    reader.start()

    def send(message):
        transcript.append({'dir': 'in', 'msg': redact(message, workspace)})
        process.stdin.write(json.dumps(message) + '\n')
        process.stdin.flush()

    def request(number, method, params):
        send({'id': number, 'method': method, 'params': params})

    try:
        request(1, 'initialize', {'clientInfo': CLIENT})
        thread_id = turn_id = None
        command_id = None
        steered = steer_item_during_command = command_completed = completed = False
        output = ''
        while not completed or not steered:
            line = lines.get(timeout=90)
            if line is None:
                raise RuntimeError('Codex exited before the steer experiment finished.')
            message = json.loads(line)
            method = message.get('method')
            if method and 'id' in message:
                raise RuntimeError('Codex requested interactive input during the experiment.')
            if method not in NOTIFICATIONS and 'id' not in message:
                continue
            if 'error' in message:
                raise RuntimeError(f"Codex rejected experiment request {message['id']}.")
            transcript.append({'dir': 'out', 'msg': redact(message, workspace)})
            params = message.get('params', {})
            if message.get('id') == 1:
                send({'method': 'initialized'})
                request(2, 'thread/start', {'cwd': workspace})
            elif message.get('id') == 2:
                thread_id = message['result']['thread']['id']
                request(3, 'turn/start', {'threadId': thread_id, 'input': [{'type': 'text', 'text': PROMPT}]})
            elif message.get('id') == 3:
                turn_id = message['result']['turn']['id']
            elif message.get('id') == 4:
                steered = message['result']['turnId'] == turn_id
                if not steered:
                    raise RuntimeError('Codex acknowledged a different turn for the steer.')
            elif method == 'turn/started':
                turn_id = params['turn']['id']
            elif method == 'item/started' and params['item']['type'] == 'commandExecution':
                if COMMAND.lower() in params['item']['command'].lower() and command_id is None:
                    command_id = params['item']['id']
                    request(4, 'turn/steer', {'threadId': thread_id, 'expectedTurnId': turn_id,
                                             'input': [{'type': 'text', 'text': STEER}]})
            elif method == 'item/started' and params['item']['type'] == 'userMessage':
                if command_id and not command_completed:
                    steer_item_during_command = any(item.get('text') == STEER for item in params['item']['content'])
            elif method == 'item/completed' and params['item']['id'] == command_id:
                command_completed = params['item']['status'] == 'completed'
            elif method == 'item/agentMessage/delta' and command_completed:
                output += params['delta']
            elif method == 'turn/completed':
                completed = params['turn']['status'] == 'completed'
                if not completed or not command_id:
                    raise RuntimeError('Codex did not complete the slow tool turn.')
        if not command_completed or not steer_item_during_command or 'CARSTEER' not in output:
            raise RuntimeError('The completed turn did not demonstrate steer delivery after the tool.')
        return transcript
    finally:
        process.stdin.close()
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()
        reader.join(timeout=5)
        process.stdout.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path)
    parser.add_argument('--codex', default='codex')
    options = parser.parse_args()
    codex = shutil.which(options.codex)
    if codex is None:
        parser.exit(1, 'The Codex CLI is required.\n')
    codex = str(Path(codex).absolute())
    version = subprocess.check_output([codex, '--version'], text=True, timeout=8).strip()
    if subprocess.run([codex, 'login', 'status'], stdout=subprocess.DEVNULL,
                      stderr=subprocess.DEVNULL, timeout=8).returncode:
        parser.exit(1, 'Sign in using the Codex CLI before recording a fixture.\n')

    with tempfile.TemporaryDirectory(prefix='car-codex-') as workspace:
        transcript = capture(codex, workspace)
    header = {'cli': 'codex', 'version': version,
              'capturedAt': datetime.datetime.now(datetime.timezone.utc).isoformat(), 'kind': 'recorded'}
    options.output.parent.mkdir(parents=True, exist_ok=True)
    options.output.write_text(''.join(json.dumps(line) + '\n' for line in [header, *transcript]), encoding='utf-8')


if __name__ == '__main__':
    main()
