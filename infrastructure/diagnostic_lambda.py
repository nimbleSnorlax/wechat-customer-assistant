import hashlib
import hmac
import json
import os
import re
import time

import boto3

devices = boto3.client("dynamodb")
logs = boto3.client("logs")
TABLE = os.environ["DEVICE_TABLE"]
GROUP = os.environ["LOG_GROUP"]
STAMP = re.compile(r"^\d{4}-\d{2}-\d{2}T[0-9:.+\-]+ ")
SAFE = re.compile(r"^[A-Za-z0-9 .,:;=+_\-()\[\]{}<>/]*$")
ALLOWED = (
    "connect-wechat:", "verify-and-reply:", "verify-and-group:", "read-config:",
    "read-background-message:", "resolve-contacts:", "reply-delivery-unconfirmed:",
    "group-delivery-unconfirmed:", "Contact profile:", "Contact lookup:",
    "Incoming check failed:", "WeChat worker:", "Local workbench read interrupted;",
    "Could not bring WeChat", "The local history account", "Reply skipped",
    "Verified current incoming text;", "Reply delivery confirmed.",
    "Image delivery could not be confirmed:", "Lookup notice deferred", "Group rename:",
    "New incoming text queued.", "Listener registered.", "Recovered incoming message",
    "Verified incoming message", "Worker stage:", "Inbox stage:",
)


def reply(status, body):
    return {"statusCode": status, "headers": {"Content-Type": "application/json"}, "body": json.dumps(body)}


def handler(event, context):
    try:
        raw = event.get("body", "")
        if not isinstance(raw, str) or len(raw) > 65536 or event.get("isBase64Encoded"):
            return reply(400, {"ok": False})
        value = json.loads(raw)
        if not isinstance(value, dict) or not re.fullmatch(r"[0-9a-f]{64}", value.get("device", "")):
            return reply(400, {"ok": False})
        device = value["device"]
        action = value.get("action")
        if action == "register":
            found = devices.get_item(TableName=TABLE, Key={"device": {"S": device}}, ConsistentRead=True).get("Item")
            if not found:
                print("pending-device " + device)
            return reply(200, {"approved": bool(found and found.get("enabled", {}).get("BOOL") is True)})
        if action != "upload":
            return reply(400, {"ok": False})
        auth = (event.get("headers") or {}).get("authorization", "")
        if (not re.fullmatch(r"Bearer [0-9a-f]{64}", auth)
                or not hmac.compare_digest(hashlib.sha256(auth[7:].encode("ascii")).hexdigest(), device)):
            return reply(403, {"ok": False})
        found = devices.get_item(TableName=TABLE, Key={"device": {"S": device}}, ConsistentRead=True).get("Item")
        if not found or found.get("enabled", {}).get("BOOL") is not True:
            return reply(403, {"ok": False})
        lines = value.get("lines")
        if not isinstance(lines, list) or not 0 < len(lines) <= 500:
            return reply(400, {"ok": False})
        for line in lines:
            if not isinstance(line, str) or len(line) > 1200 or not STAMP.match(line):
                return reply(400, {"ok": False})
            message = STAMP.sub("", line, count=1)
            if not SAFE.fullmatch(message) or not message.startswith(ALLOWED):
                return reply(400, {"ok": False})
        stream = "device-" + device[:32]
        try:
            logs.create_log_stream(logGroupName=GROUP, logStreamName=stream)
        except logs.exceptions.ResourceAlreadyExistsException:
            pass
        now = int(time.time() * 1000)
        logs.put_log_events(logGroupName=GROUP, logStreamName=stream,
                            logEvents=[{"timestamp": now, "message": line} for line in lines])
        return reply(200, {"ok": True})
    except (ValueError, TypeError, AttributeError, json.JSONDecodeError):
        return reply(400, {"ok": False})
