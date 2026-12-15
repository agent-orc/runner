#!/usr/bin/env python3
"""Capture both ACP prompt replies when agy steers during a slow command."""

import argparse
import datetime
import json
import os
from pathlib import Path
import queue
import re
import shutil
import subprocess
import tempfile
import threading
import time


COMMAND = "Start-Sleep -Seconds 5" if os.name == "nt" else "sleep 5"
PROMPT = f"Run {COMMAND} with your shell tool, wait for it to finish, then reply DONE."
STEER = "After the command finishes, include CARSTEER in your final answer."
CLIENT = {"name": "coding-agent-runner", "version": "1.0.0"}


def capture(agy, workspace):
    transcript = []
    session_ids = {}
    shell_tools = set()
    replies = {}
    lines = queue.Queue()
    process = subprocess.Popen(
        [agy, "acp", "--dangerously-skip-permissions"],
        cwd=workspace, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL, text=True, encoding="utf-8",
        env=dict(os.environ, AGY_CLI_DISABLE_AUTO_UPDATE="true"),
    )

    def read():
        try:
            for line in process.stdout:
                lines.put(line)
        finally:
            lines.put(None)

    def redact(value, key=""):
        if isinstance(value, dict):
            return {field: redact(item, field) for field, item in value.items()}
        if isinstance(value, list):
            return [redact(item, key) for item in value]
        if isinstance(value, str):
            if key.lower() in {"accesstoken", "refreshtoken", "idtoken", "authorization", "apikey", "credential",
                               "sessiontoken", "access_token", "refresh_token", "id_token", "api_key", "session_token"}:
                return "<redacted-token>"
            if key.lower() in {"sessionid", "conversationid", "sendersessionid", "recipientsessionid"}:
                return session_ids.setdefault(value, f"acp-session-{len(session_ids) + 1}")
            for path, replacement in ((workspace, "/workspace"), (str(Path.home()), "/home/redacted")):
                value = value.replace(path, replacement).replace(path.replace("\\", "/"), replacement)
            value = re.sub(r"[\w.+-]+@[\w.-]+\.[a-zA-Z]{2,}", "<redacted-email>", value)
            return re.sub(r"\b(?:ya29\.[\w.-]+|AIza[\w-]{25,}|eyJ[\w.-]{20,})\b", "<redacted-token>", value)
        return value

    def send(message):
        frame = {"jsonrpc": "2.0", **message}
        transcript.append({"dir": "in", "msg": redact(frame)})
        process.stdin.write(json.dumps(frame) + "\n")
        process.stdin.flush()

    def request(number, method, **params):
        send({"id": number, "method": method, "params": params})

    def prompt(number, session, text):
        request(number, "session/prompt", sessionId=session, prompt=[{"type": "text", "text": text}])

    reader = threading.Thread(target=read, daemon=True)
    reader.start()
    try:
        request(1, "initialize", protocolVersion=1, clientCapabilities={}, clientInfo=CLIENT)
        deadline = time.monotonic() + 120
        session = None
        steered = False
        output = []
        while replies.keys() != {3, 4}:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise RuntimeError("Timed out waiting for the two ACP prompt replies.")
            line = lines.get(timeout=remaining)
            if line is None:
                raise RuntimeError("agy exited before the steer experiment finished.")
            message = json.loads(line)
            transcript.append({"dir": "out", "msg": redact(message)})
            method = message.get("method")
            number = message.get("id")
            params = message.get("params", {})
            if method == "session/request_permission":
                option = next((option for option in params["options"] if option["kind"] == "allow_once"), None)
                outcome = {"outcome": "selected", "optionId": option["optionId"]} if option else {"outcome": "cancelled"}
                send({"id": number, "result": {"outcome": outcome}})
            elif method and number is not None:
                send({"id": number, "error": {"code": -32601, "message": "Unsupported ACP client method."}})
            elif "error" in message:
                raise RuntimeError(f"agy rejected request {number} with code {message['error']['code']}.")
            elif number == 1:
                if message["result"]["protocolVersion"] != 1:
                    raise RuntimeError("agy did not negotiate ACP v1.")
                request(2, "session/new", cwd=workspace, mcpServers=[])
            elif number == 2:
                session = message["result"]["sessionId"]
                prompt(3, session, PROMPT)
            elif number in (3, 4):
                replies[number] = message["result"]["stopReason"]
                if number == 3 and not steered:
                    raise RuntimeError("The first prompt finished before the slow tool call started.")
            elif method == "session/update" and params.get("sessionId") == session:
                update = params["update"]
                tool_id = update.get("toolCallId")
                if tool_id and COMMAND.lower() in json.dumps(update.get("rawInput", "")).lower():
                    shell_tools.add(tool_id)
                if tool_id in shell_tools and update.get("status") == "in_progress" and not steered:
                    steered = True
                    prompt(4, session, STEER)
                if steered and update["sessionUpdate"] == "agent_message_chunk":
                    output.append(update["content"].get("text", ""))

        if replies[4] != "end_turn" or "CARSTEER" not in "".join(output):
            raise RuntimeError("agy did not answer the steer with the requested marker.")
        return transcript, replies
    finally:
        try:
            process.stdin.close()
        except BrokenPipeError:
            pass
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()
        reader.join(timeout=2)
        process.stdout.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--agy", default="agy", help="agy executable name or path")
    parser.add_argument("--output", type=Path, default=Path("tests/fixtures/agy/steer.recorded.jsonl"))
    args = parser.parse_args()
    executable = shutil.which(args.agy)
    if executable is None and args.agy == "agy":
        default = Path.home() / ".local/bin/agy"
        if os.name == "nt":
            default = Path(os.environ["LOCALAPPDATA"]) / "agy/bin/agy.exe"
        executable = shutil.which(default)
    if executable is None:
        parser.exit(1, "agy is missing. Install the Antigravity CLI before capturing a fixture.\n")
    agy = str(Path(executable).resolve())
    try:
        version = subprocess.check_output([agy, "--version"], stderr=subprocess.DEVNULL, text=True, timeout=8).strip()
        match = re.search(r"\b(\d+)\.(\d+)\.(\d+)(-[\w.-]+)?", version)
        if not match or tuple(map(int, match.groups()[:3])) < (1, 5, 31) or (
            match.groups()[:3] == ("1", "5", "31") and match[4]
        ):
            parser.exit(1, "agy 1.5.31 or newer is required for the steer capture.\n")
        if subprocess.run([agy, "login", "--status"], stdin=subprocess.DEVNULL,
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=8).returncode:
            parser.exit(1, "Sign in with agy before capturing a fixture.\n")
        with tempfile.TemporaryDirectory(prefix="car-agy-capture-") as workspace:
            transcript, replies = capture(agy, workspace)
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError, queue.Empty) as error:
        # Keep raw output and subprocess exceptions out of the report.
        detail = str(error) if type(error) is RuntimeError else "agy version probe or ACP capture failed."
        parser.exit(1, detail + "\n")

    args.output.parent.mkdir(parents=True, exist_ok=True)
    header = {"cli": "agy", "version": version, "capturedAt": datetime.datetime.now(datetime.timezone.utc).isoformat(),
              "kind": "recorded"}
    with args.output.open("w", encoding="utf-8") as file:
        for record in [header, *transcript]:
            file.write(json.dumps(record, separators=(",", ":")) + "\n")
    print(f"Captured {args.output}. Original prompt: {replies[3]}. Steered prompt: {replies[4]}.")


if __name__ == "__main__":
    main()
