"""Send a limited set of operational diagnostics to the owner's AWS account."""

from __future__ import annotations

import base64
import ctypes
import ctypes.wintypes
import hashlib
import json
import os
import re
import secrets
import time
import urllib.error
import urllib.request
from pathlib import Path

# Populated for the owner's deployment. An empty URL disables cloud diagnostics.
ENDPOINT = "https://weibxgea5qj5uvoczbp6uqxspy0pyoqb.lambda-url.us-west-1.on.aws/"
INTERVAL = 5
REGISTER_INTERVAL = 60
MAX_CHUNK = 48 * 1024
TIMESTAMP = re.compile(r"^\d{4}-\d{2}-\d{2}T[0-9:.+\-]+ ")
SAFE_TEXT = re.compile(r"^[A-Za-z0-9 .,:;=+_\-()\[\]{}<>/]*$")
ALLOWED = (
    "connect-wechat:", "verify-and-reply:", "verify-and-group:", "read-config:",
    "read-background-message:", "resolve-contacts:", "reply-delivery-unconfirmed:",
    "group-delivery-unconfirmed:", "Contact profile:", "Contact lookup:",
    "Incoming check failed:", "WeChat worker:", "Local workbench read interrupted;",
    "Could not bring WeChat", "The local history account", "Reply skipped",
    "Verified current incoming text;", "Reply delivery confirmed.",
    "Image delivery could not be confirmed:", "Lookup notice deferred",
    "Group rename:", "group-rename-recovery:", "group-rename-release:",
    "New incoming text queued.", "Listener registered.",
    "Recovered incoming message", "Verified incoming message", "Worker stage:", "Inbox stage:",
)
RENAME_RECOVERY_EVENTS = {
    "Group rename recovery: claimed recorded group.",
    "Group rename recovery: checking group members.",
    "Group rename recovery: verified and completed.",
}


class Blob(ctypes.Structure):
    _fields_ = [("size", ctypes.wintypes.DWORD), ("data", ctypes.POINTER(ctypes.c_byte))]


def protect(value: bytes, decrypt: bool = False) -> bytes:
    """Use the current Windows account; never put the upload secret in the release."""
    if os.name != "nt":
        raise OSError("Cloud diagnostics requires Windows user protection")
    raw = ctypes.create_string_buffer(value)
    source = Blob(len(value), ctypes.cast(raw, ctypes.POINTER(ctypes.c_byte)))
    result = Blob()
    crypt = ctypes.windll.crypt32
    kernel = ctypes.windll.kernel32
    kernel.LocalFree.argtypes = [ctypes.c_void_p]
    kernel.LocalFree.restype = ctypes.c_void_p
    fn = crypt.CryptUnprotectData if decrypt else crypt.CryptProtectData
    if decrypt:
        ok = fn(ctypes.byref(source), None, None, None, None, 1, ctypes.byref(result))
    else:
        ok = fn(ctypes.byref(source), None, None, None, None, 1, ctypes.byref(result))
    if not ok:
        raise ctypes.WinError()
    try:
        return ctypes.string_at(result.data, result.size)
    finally:
        kernel.LocalFree(result.data)


def write_json(path: Path, data: dict):
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_text(json.dumps(data), encoding="utf-8")
    os.replace(tmp, path)


def load_device(data: Path):
    path = data / "cloud-diagnostics-device.json"
    if path.exists():
        saved = json.loads(path.read_text(encoding="utf-8"))
        token = protect(base64.b64decode(saved["protected"]), decrypt=True).decode("ascii")
    else:
        token = secrets.token_hex(32)
        write_json(path, {"protected": base64.b64encode(protect(token.encode("ascii"))).decode("ascii")})
    if not re.fullmatch(r"[0-9a-f]{64}", token):
        raise ValueError("Invalid diagnostic identity")
    device = hashlib.sha256(token.encode("ascii")).hexdigest()
    (data / "cloud-diagnostics-id.txt").write_text(device + "\n", encoding="ascii")
    return token, device


def safe_line(line: str):
    if not TIMESTAMP.match(line) or len(line) > 1200:
        return None
    message = TIMESTAMP.sub("", line, count=1)
    if not SAFE_TEXT.fullmatch(message) or not (message.startswith(ALLOWED) or message in RENAME_RECOVERY_EVENTS):
        return None
    return line


def post(endpoint: str, payload: dict, token: str | None = None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    request = urllib.request.Request(endpoint, json.dumps(payload).encode("utf-8"), headers, method="POST")
    with urllib.request.urlopen(request, timeout=8) as response:
        return json.load(response)


def upload_once(data: Path, token: str, device: str, endpoint: str, *, source: str = "worker"):
    if source not in {"worker", "app"}:
        raise ValueError("Unknown diagnostic source")
    state_path = data / ("cloud-diagnostics-cursor.json" if source == "worker" else "cloud-diagnostics-app-cursor.json")
    try:
        state = json.loads(state_path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        state = {}
    path = data / ("automation-worker.log" if source == "worker" else "automation-app.log")
    try:
        with path.open("rb") as stream:
            stat = os.fstat(stream.fileno())
            ident = str(stat.st_ino)
            offset = state.get("offset", 0) if state.get("file") == ident else 0
            if type(offset) is not int or offset < 0 or offset > stat.st_size:
                offset = 0
            stream.seek(offset)
            raw = stream.read(MAX_CHUNK)
    except FileNotFoundError:
        return
    end = raw.rfind(b"\n") + 1
    if not end:
        return
    batch = b"".join(raw[:end].splitlines(keepends=True)[:500])
    lines = [safe for line in batch.decode("utf-8", errors="replace").splitlines()
             if (safe := safe_line(line)) is not None]
    if lines:
        post(endpoint, {"action": "upload", "device": device, "lines": lines}, token)
    write_json(state_path, {"file": ident, "offset": offset + len(batch)})


def monitor(stop, data: Path, endpoint: str = ENDPOINT):
    if not endpoint.startswith("https://"):
        return
    approved = False
    while not stop.is_set():
        if not (data / "cloud-diagnostics-enabled").is_file():
            approved = False
            stop.wait(INTERVAL)
            continue
        try:
            token, device = load_device(data)
            if not approved:
                approved = post(endpoint, {"action": "register", "device": device}).get("approved") is True
                write_json(data / "cloud-diagnostics-status.json", {"approved": approved})
            if approved:
                upload_once(data, token, device, endpoint)
                upload_once(data, token, device, endpoint, source="app")
        except (OSError, ValueError, KeyError, TypeError, urllib.error.URLError):
            approved = False
            try:
                write_json(data / "cloud-diagnostics-status.json", {"approved": False})
            except OSError:
                pass
        stop.wait(INTERVAL if approved else REGISTER_INTERVAL)
