from __future__ import annotations

import base64
import hashlib
import json
import os
import sqlite3
import struct
import sys
import re
import unicodedata
from collections import Counter
from contextlib import closing, contextmanager, redirect_stdout
from datetime import datetime, timedelta
from pathlib import Path
from shutil import copyfileobj
from tempfile import TemporaryDirectory
from uuid import uuid4
from xml.etree import ElementTree

from wechat_cli.core.context import AppContext
from wechat_cli.core.db_cache import DBCache
from wechat_cli.core.messages import (
    MSG_TYPE_FILTERS,
    _build_message_filters,
    _is_safe_msg_table_name,
    _iter_table_contexts,
    _load_name2id_maps,
    _load_search_contexts_from_db,
    decompress_content,
    format_msg_type,
    resolve_chat_context,
)

PER_CHAT = 30
HISTORY_PAGE_ROWS = 1000
MIN_REPLY_CONTEXT = 5
REPLY_CONTEXT_LIMIT = 50
DEFAULT_REPLY_CONTEXT = 20
MAX_TRAILING_REPLY_IMAGES = 8
WECHAT_ALIAS = re.compile(r"[A-Za-z0-9_-]{1,60}")
READER_WINDOWS_MODULES = ""
CONTACT_LABEL_FIELD = 30
SYSTEM_CONTACTS = {"filehelper", "weixin", "fmessage", "medianote", "newsapp", "brandsessionholder",
                   "notifymessage", "weixinreminder", "appbrandcustomerservicemsg"}


def read_varint(data, offset):
    value = 0
    for shift in range(0, 70, 7):
        if offset >= len(data):
            break
        byte = data[offset]
        offset += 1
        value |= (byte & 0x7f) << shift
        if not byte & 0x80:
            return value, offset
    raise ValueError("Incomplete contact data")


def contact_label_ids(data):
    """Read the comma-separated label IDs from a WeChat contact's extension data."""
    if not isinstance(data, bytes):
        return None
    offset = 0
    labels = None
    while offset < len(data):
        field, offset = read_varint(data, offset)
        wire_type = field & 7
        if field < 8 or (field >> 3 == CONTACT_LABEL_FIELD and wire_type != 2):
            raise ValueError("Unsupported contact label layout")
        if wire_type == 0:
            _, offset = read_varint(data, offset)
            continue
        if wire_type == 2:
            size, offset = read_varint(data, offset)
        elif wire_type in (1, 5):
            size = 8 if wire_type == 1 else 4
        else:
            raise ValueError("Unsupported contact data")
        end = offset + size
        if end > len(data):
            raise ValueError("Incomplete contact data")
        if field >> 3 == CONTACT_LABEL_FIELD:
            value = data[offset:end]
            if not re.fullmatch(rb"[0-9,]*", value):
                raise ValueError("Unsupported contact label data")
            if labels is None:
                labels = set()
            labels.update(int(part) for part in value.split(b",") if part)
        offset = end
    return labels


class ContactDirectoryError(ValueError):
    pass


def local_wechat_directories():
    import winreg

    roots = {Path.home(), Path.home() / "Documents"}
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders") as key:
            documents = winreg.QueryValueEx(key, "Personal")[0]
        documents = Path(os.path.expandvars(documents))
        if documents.is_absolute():
            roots.add(documents)
    except OSError:
        pass
    appdata = os.environ.get("APPDATA")
    if appdata:
        configs = Path(appdata) / "Tencent" / "xwechat" / "config"
        for ini in configs.glob("*.ini"):
            try:
                with ini.open("rb") as config_file:
                    raw = config_file.read(4097)
                if len(raw) > 4096:
                    continue
                try:
                    encoding = "utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig"
                    value = raw.decode(encoding).strip()
                except UnicodeDecodeError:
                    value = raw.decode("gbk").strip()
                if value and not any(character in value for character in "\r\n\x00"):
                    folder = Path(os.path.expandvars(value))
                    if folder.is_absolute():
                        roots.add(folder)
            except (OSError, UnicodeError):
                pass
    directories = set()
    for root in roots:
        account_root = root if root.name.casefold() == "xwechat_files" else root / "xwechat_files"
        for candidate in account_root.glob("*/db_storage"):
            if (candidate / "contact" / "contact.db").is_file():
                directories.add(candidate.resolve())
    return sorted(directories), any((root / "WeChat Files").is_dir() for root in roots)


def initialize_reader(config_path, process_id, alias=""):
    if os.name != "nt" or type(process_id) is not int or process_id <= 0:
        raise ContactDirectoryError("请先登录一个受支持的电脑版微信。")
    from wechat_cli.keys import extract_keys

    config_path = Path(config_path)
    candidates, has_legacy_storage = local_wechat_directories()
    if not candidates:
        if has_legacy_storage:
            raise ContactDirectoryError("只找到旧版微信历史目录。请打开电脑版微信 4.x，导入旧记录后再识别。")
        raise ContactDirectoryError("微信聊天资料还在加载。加载完成后，请重新识别微信。")
    config_path.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=config_path.parent) as scratch:
        matched = None
        for index, directory in enumerate(candidates):
            candidate_dir = Path(scratch) / str(index)
            candidate_dir.mkdir()
            keys = candidate_dir / "all_keys.json"
            candidate = candidate_dir / "config.json"
            try:
                with open(os.devnull, "w", encoding="utf-8") as discard, redirect_stdout(discard):
                    extract_keys(str(directory), str(keys), pid=process_id)
                    candidate.write_text(json.dumps({"db_dir": str(directory)}), encoding="utf-8")
                    app = AppContext(str(candidate))
                    try:
                        source = read_source_identity(app)
                    finally:
                        app.cache.cleanup()
            except (RuntimeError, OSError, ValueError, TypeError, sqlite3.Error):
                continue
            if not source["historyAvailable"] or alias and alias.casefold() not in {
                    source["alias"].casefold(), source["profile"].casefold()}:
                continue
            if matched is not None:
                raise ContactDirectoryError("当前进程匹配到多个账号资料。请重新登录需要使用的微信账号。")
            matched = source, keys, candidate
        if matched:
            source, keys, candidate = matched
            saved_keys = config_path.with_name(f"wechat-reader-{uuid4().hex}.keys.json")
            candidate.write_text(json.dumps({"db_dir": source["dbDir"], "keys_file": str(saved_keys)}),
                                 encoding="utf-8")
            keys.rename(saved_keys)
            try:
                candidate.replace(config_path)
            except OSError:
                saved_keys.unlink(missing_ok=True)
                raise
            return {"state": "ready", "profile": source["profile"]}
    raise ContactDirectoryError("暂时无法读取当前账号的资料。请保持微信登录并重新识别。")


@contextmanager
def contact_snapshot(app):
    path = app.cache.get("contact/contact.db")
    if not path:
        path = Path(app.decrypted_dir) / "contact" / "contact.db"
        if not path.is_file():
            raise ContactDirectoryError("暂时无法读取本机微信通讯录。")
    snapshot = Path(path).resolve().as_uri() + "?mode=ro"
    with closing(sqlite3.connect(snapshot, uri=True, timeout=3)) as connection:
        yield connection


def source_identity(app, connection):
    directory = Path(app.db_dir)
    if directory.name.casefold() != "db_storage":
        raise ContactDirectoryError("请选择对应微信账号的本机 db_storage 资料。")
    folder = directory.parent.name
    stem = re.sub(r"_(?:[a-z0-9]{4}|[0-9a-f]{5,})$", "", folder, flags=re.I)
    rows = connection.execute(
        "SELECT username, alias, nick_name FROM contact WHERE username COLLATE NOCASE IN (?, ?)", (folder, stem)
    ).fetchall()
    if len(rows) != 1 or not rows[0][0]:
        raise ContactDirectoryError("无法核对本机资料所属的微信账号。")
    profile, alias, name = rows[0]
    return {"profile": profile, "alias": alias or profile, "name": name or profile,
            "historyAvailable": bool(app.msg_db_keys), "dbDir": str(directory.resolve()),
            "keysFile": app.keys_file}


def read_source_identity(app, expected_owner=None):
    with contact_snapshot(app) as connection:
        source = source_identity(app, connection)
    if expected_owner is not None and source["profile"] != expected_owner:
        raise ContactDirectoryError("本机只读资料与当前微信账号不一致。")
    return source


@contextmanager
def contact_directory(config_path, profile):
    app = AppContext(config_path)
    with contact_snapshot(app) as connection:
        source = source_identity(app, connection)
        if not profile or source["profile"] != profile:
            raise ContactDirectoryError("本机只读资料与当前微信账号不一致。")
        if not WECHAT_ALIAS.fullmatch(source["alias"]):
            raise ContactDirectoryError("无法核对本机资料所属的微信账号。")
        yield connection, source["alias"]


def directory_contacts(connection, profile, owner):
    rows = connection.execute(
        "SELECT username, alias, remark, nick_name, extra_buffer FROM contact "
        "WHERE local_type=1 AND delete_flag=0 AND username IS NOT NULL"
    )
    contacts = []
    for username, alias, remark, nickname, extra in rows:
        if (not username or username == profile or username.startswith("gh_") or username.endswith("@chatroom")
                or username in SYSTEM_CONTACTS):
            continue
        alias = alias or username
        name = (remark or nickname or username).strip()
        if not WECHAT_ALIAS.fullmatch(alias) or alias.casefold() == owner.casefold() or not 0 < len(name) <= 80:
            continue
        contacts.append((name, alias, nickname or "", username, extra))
    return contacts


def moments_group_directory(config_path, profile):
    with contact_directory(config_path, profile) as (connection, _):
        rows = connection.execute(
            "SELECT username, remark, nick_name FROM contact "
            "WHERE delete_flag=0 AND username LIKE '%@chatroom' ORDER BY username"
        )
        groups = [{"id": username, "name": (remark or nickname or username).strip() or username}
                  for username, remark, nickname in rows]
    return {"groups": sorted(groups, key=lambda group: (group["name"].casefold(), group["id"]))}


@contextmanager
def moments_snapshot(app, key):
    path = app.cache.get(key)
    if not path:
        yield None
        return
    with closing(sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro", uri=True, timeout=3)) as db:
        yield db


def moments_group_messages(config_path, profile, group, after, since, limit):
    app = AppContext(config_path)
    try:
        read_source_identity(app, profile)
        context = resolve_chat_context(group, app.msg_db_keys, app.cache, app.decrypted_dir)
        if not context or context["username"] != group or not context["is_group"] or not context["db_path"]:
            return {"messages": []}
        candidates = {}
        kinds = {1: "text", 3: "image", 43: "video"}
        for index, shard in enumerate(_iter_table_contexts(context)):
            table = shard["table_name"]
            if not _is_safe_msg_table_name(table):
                raise ValueError("Invalid message table")
            snapshot = Path(shard["db_path"]).resolve().as_uri() + "?mode=ro"
            with closing(sqlite3.connect(snapshot, uri=True, timeout=3)) as connection:
                senders = _load_name2id_maps(connection)
                for position, timestamp, local_id, server_id, kind, sender, body, content_type in connection.execute(
                    f"SELECT sort_seq, create_time, local_id, server_id, local_type & 4294967295, real_sender_id, "
                    f"message_content, WCDB_CT_message_content FROM [{table}] "
                    "WHERE sort_seq > ? AND create_time >= ? AND (local_type & 4294967295) IN (1, 3, 43) "
                    "ORDER BY sort_seq LIMIT ?", (after, since, limit + 1)
                ):
                    content = readable_text(body, content_type)
                    user = senders.get(sender, "")
                    if user:
                        content = content.removeprefix(user + ":\n")
                    if kind == 1:
                        reference, description, text = None, "", content
                    else:
                        identifiers = tuple(dict.fromkeys(re.findall(
                            r'\b(?:md5|rawmd5|filemd5)="([0-9a-f]{32})"', content, re.I
                        )))
                        description = "群消息中的图片" if kind == 3 else "群消息中的视频"
                        reference, text = [timestamp, local_id, server_id, identifiers], ""
                    author = user or (index, sender)
                    row = (timestamp, server_id, author, kinds[kind], text, description, reference)
                    old = candidates.setdefault(position, row)
                    if old != row and (not server_id or old[:2] != row[:2]):
                        raise ContactDirectoryError("群消息位置无法区分，已暂停读取这个群以避免漏发。")
        aliases = {}
        messages = []
        for position, (stamp, _, author, kind, text, description, reference) in sorted(candidates.items())[:limit]:
            label = aliases.setdefault(author, f"成员 {len(aliases) + 1}")
            messages.append({"id": position, "sender": label, "time": datetime.fromtimestamp(stamp).isoformat(),
                             "kind": kind, "text": text, "modelText": mask_history_text(text)[:1200],
                             "description": description, "reference": reference})
        return {"messages": messages}
    finally:
        app.cache.cleanup()


def moment_media_suffix(data):
    if data.startswith(b"\xff\xd8\xff") and data.endswith(b"\xff\xd9"):
        return ".jpg"
    if data.startswith(b"\x89PNG\r\n\x1a\n") and data.endswith(b"IEND\xaeB`\x82"):
        return ".png"
    if data.startswith(b"BM") and len(data) > 14 and int.from_bytes(data[2:6], "little") == len(data):
        return ".bmp"
    return ""


def decode_moment_photo(data, config):
    if moment_media_suffix(data):
        return data
    if data[:6] == b"\x07\x08V2\x08\x07":
        # WeChat V2 containers use an account-specific image key, separate from the DB key.
        from Crypto.Cipher import AES
        from Crypto.Util.Padding import unpad
        key = config.get("image_aes_key", "")
        xor = config.get("image_xor_key")
        if not isinstance(key, str) or not key.isascii() or len(key) != 16 or type(xor) is not int or not 0 <= xor <= 255:
            return b""
        if len(data) < 31:
            return b""
        plain_size, xor_size = struct.unpack_from("<II", data, 6)
        end = len(data) - xor_size
        cipher = AES.new(key.encode(), AES.MODE_ECB)
        for size in dict.fromkeys((plain_size // 16 * 16 + 16, plain_size)):
            if not size or size % 16 or 15 + size > end:
                continue
            head = cipher.decrypt(data[15:15 + size])
            for candidate in (head[:plain_size], head):
                try:
                    candidate = unpad(candidate, 16) if len(candidate) == size else candidate
                except ValueError:
                    pass
                photo = candidate + data[15 + size:end] + bytes(value ^ xor for value in data[end:])
                if moment_media_suffix(photo):
                    return photo
        return b""
    if data:
        # Older clients XOR the entire image with a single byte.
        for first in (0xFF, 0x89, 0x42):
            key = data[0] ^ first
            if bytes(value ^ key for value in data[:8]).startswith((b"\xff\xd8\xff", b"\x89PNG\r\n\x1a\n", b"BM")):
                photo = bytes(value ^ key for value in data)
                if moment_media_suffix(photo):
                    return photo
    return b""


def moments_media_path(root, group, kind, reference, resources):
    stamp, local_id, server_id, identifiers = reference
    month = datetime.fromtimestamp(stamp).strftime("%Y-%m")
    group_cache = root / "msg" / "attach" / hashlib.md5(group.encode()).hexdigest() / month
    hashes = list(identifiers)
    if resources is not None:
        for (packed,) in resources.execute(
            "SELECT packed_info FROM MessageResourceInfo r JOIN ChatName2Id c ON c.rowid=r.chat_id "
            "WHERE c.user_name=? AND r.message_create_time=? AND r.message_local_id=? AND r.message_svr_id=?",
            (group, stamp, local_id, server_id),
        ):
            if isinstance(packed, str):
                packed = packed.encode()
            hashes.extend(x.decode() for x in re.findall(rb"[a-f0-9]{32}", packed or b"", re.I))
    hashes = [item.lower() for item in dict.fromkeys(hashes) if re.fullmatch(r"[0-9a-f]{32}", item, re.I)]
    if kind == "image":
        paths = (group_cache / "Img" / (item + suffix) for suffix in ("_h.dat", ".dat", ".jpg", ".png") for item in hashes)
    else:
        paths = (folder / (item + ".mp4")
                 for folder in (group_cache / "Video", root / "msg" / "video" / month) for item in hashes)
    return next((path for path in paths if path.is_file() and path.resolve().is_relative_to(root)), None)


def moments_materials(config_path, profile, group, items, output):
    app = AppContext(config_path)
    config = json.loads(Path(config_path).read_text(encoding="utf-8"))
    folder = Path(output)
    try:
        source = read_source_identity(app, profile)
        root = Path(source["dbDir"]).parent
        files = [None] * len(items)
        missing = ""
        with moments_snapshot(app, "message/message_resource.db") as resources:
            for index, row in enumerate(items):
                kind = row["kind"]
                path = moments_media_path(root, group, kind, row["reference"], resources)
                if not path:
                    missing = "群消息的部分原图或视频尚未同步到这台电脑。"
                    continue
                if kind == "video":
                    with path.open("rb") as video:
                        if video.read(12)[4:8] != b"ftyp":
                            missing = "视频尚未同步完整，等待原视频。"
                            continue
                    asset = folder / f"{index:02d}.mp4"
                    with path.open("rb") as video, asset.open("wb") as target:
                        copyfileobj(video, target)
                else:
                    data = decode_moment_photo(path.read_bytes(), config)
                    suffix = moment_media_suffix(data)
                    if not suffix:
                        missing = "本机暂时读取不到群里对应的原图，已保留这组素材。"
                        continue
                    asset = folder / f"{index:02d}{suffix}"
                    asset.write_bytes(data)
                files[index] = str(asset)
        return {"files": files, "missing": missing}
    finally:
        app.cache.cleanup()


def moments_receipt(config_path, profile, caption, files, since, visibility):
    caption = caption.replace("\r\n", "\n").replace("\r", "\n")
    app = AppContext(config_path)
    try:
        read_source_identity(app, profile)
        with moments_snapshot(app, "sns/sns.db") as db:
            if db is None:
                return {"available": False, "receipt": ""}
            expected = sorted(os.path.normcase(os.path.normpath(path)) for path in files)

            def matching_media(post):
                media = post.findall("./upload_media_list/upload_media")
                paths = sorted(os.path.normcase(os.path.normpath(item.findtext("local_src_url", ""))) for item in media)
                if (media and paths == expected and post.findtext("content_desc", "") == caption
                        and post.findtext("privacyType", "0") == ("2" if visibility == "private" else "0")):
                    return media
                return []

            rows = db.execute(
                "SELECT tid, content FROM SnsPendingDraftDeletionTable "
                "WHERE status=3 AND tid!=0 AND create_time>=? ORDER BY create_time DESC", (since,)
            )
            for tid, xml in rows:
                try:
                    post = ElementTree.fromstring(xml)
                except (ElementTree.ParseError, TypeError):
                    continue
                media = matching_media(post)
                if media and all(item.findtext("is_finished") == "true" for item in media):
                    return {"available": True, "receipt": str(tid)}
            if db.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='SnsErrorMessage'").fetchone():
                columns = {column[1] for column in db.execute("PRAGMA table_info(SnsErrorMessage)")}
                code_column = "error_type" if "error_type" in columns else "NULL"
                errors = db.execute(
                    f"SELECT {code_column}, CAST(packed_info_data AS BLOB) FROM SnsErrorMessage "
                    "WHERE creat_time>=? AND COALESCE(tid,0)=0 ORDER BY creat_time DESC LIMIT 50", (since,)
                )
                single_video = len(expected) == 1 and expected[0].lower().endswith(".mp4")
                for code, packed in errors:
                    data = packed or b""
                    start = data.find(b"<publish_data>")
                    end = data.find(b"</publish_data>", start + 1)
                    if start < 0 or end < 0:
                        continue
                    try:
                        post = ElementTree.fromstring(data[start:end + len(b"</publish_data>")])
                    except ElementTree.ParseError:
                        continue
                    media = matching_media(post)
                    if media:
                        return {
                            "available": True, "receipt": "", "failed": True,
                            "errorCode": code,
                            "uploadComplete": all(item.findtext("is_finished") == "true" for item in media),
                            "videoDurationZero": single_video and media[0].findtext("duration") == "0",
                        }
    finally:
        app.cache.cleanup()
    return {"available": True, "receipt": ""}


def unique_contact_aliases(contacts):
    names = Counter(name for name, *_ in contacts)
    aliases = Counter(alias.casefold() for _, alias, *_ in contacts)
    return {alias for name, alias, *_ in contacts if names[name] == 1 and aliases[alias.casefold()] == 1}


def contact_search_text(text):
    return "".join(unicodedata.normalize("NFKC", text).casefold().split())


def search_contact_directory(config_path, profile, query, *, exact=False):
    needle = contact_search_text(query)
    if not needle:
        return {"people": []}
    matches = []
    try:
        with contact_directory(config_path, profile) as (connection, owner):
            contacts = directory_contacts(connection, profile, owner)
            unique_aliases = unique_contact_aliases(contacts)
            if exact:
                named = [(name, alias) for name, alias, nickname, _, _ in contacts
                         if needle in {contact_search_text(name), contact_search_text(nickname)}]
                if len(named) != 1 or named[0][1] not in unique_aliases:
                    return {"people": []}
                name, alias = named[0]
                return {"people": [{"id": f"uia:{owner}:{alias}", "name": name}]}
            for name, alias, nickname, username, _ in contacts:
                if alias not in unique_aliases:
                    continue
                tokens = [contact_search_text(text) for text in (name, nickname, alias, username)]
                if needle in tokens:
                    rank = 0
                elif any(term.startswith(needle) for term in tokens):
                    rank = 1
                elif any(needle in term for term in tokens):
                    rank = 2
                else:
                    continue
                matches.append((rank, name, alias))
    except ContactDirectoryError as error:
        return {"error": str(error)}
    matches.sort(key=lambda contact: (contact[0], contact[1].casefold()))
    return {"people": [{"id": f"uia:{owner}:{alias}", "name": name} for _, name, alias in matches[:20]]}


def read_contact_tag_catalog(config_path, profile):
    try:
        with contact_directory(config_path, profile) as (connection, owner):
            labels = {label_id: name.strip() for label_id, name in connection.execute(
                "SELECT label_id_, label_name_ FROM contact_label ORDER BY sort_order_, label_id_"
            ) if type(label_id) is int and label_id > 0 and isinstance(name, str) and name.strip()}
            if not labels:
                return {"owner": owner, "labels": [], "people": [], "includesUntagged": False}
            contacts = directory_contacts(connection, profile, owner)
    except ContactDirectoryError as error:
        return {"error": str(error)}

    people = []
    needs_review = False
    for name, alias, _, _, data in contacts:
        try:
            identifiers = contact_label_ids(data)
        except ValueError:
            identifiers = None
        if identifiers is None:
            needs_review = True
            continue
        tags = [name for label_id, name in labels.items() if label_id in identifiers]
        people.append({"id": f"uia:{owner}:{alias}", "name": name, "tags": tags})
    if not people and needs_review:
        return {"error": "当前微信的标签成员资料暂时无法核对。请先在微信里打开通讯录后刷新。"}
    unique_ids = {f"uia:{owner}:{alias}" for alias in unique_contact_aliases(contacts)}
    return {"owner": owner, "labels": list(labels.values()), "people": [person for person in people if person["id"] in unique_ids],
            "includesUntagged": not needs_review}


def mask_history_text(text):
    for pattern, replacement in (
        (r"https?://[^\s，。；]+", "[链接]"),
        (r"[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}", "[邮箱]"),
        (r"(?:\+?86[- ]?)?(?<!\d)1[3-9]\d{9}(?!\d)", "[手机号]"),
        (r"(?<!\d)\d{6,}[\dXx]*(?!\d)", "[编号]"),
    ):
        text = re.sub(pattern, replacement, text, flags=re.IGNORECASE)
    return text.strip()


def own_replies(config_path, chats, days, expected_owner=None):
    app = AppContext(config_path)
    owner = read_source_identity(app, expected_owner)["profile"]

    start_ts = int((datetime.now() - timedelta(days=days)).timestamp())
    filters, parameters = _build_message_filters(start_ts=start_ts, msg_type_filter=MSG_TYPE_FILTERS["text"])
    partial = False
    chat_samples = []
    for chat in chats:
        ctx = resolve_chat_context(chat, app.msg_db_keys, app.cache, app.decrypted_dir)
        if not ctx or ctx["username"] != chat or not ctx["db_path"]:
            partial = True
            continue
        entries = set()
        for table in _iter_table_contexts(ctx):
            name = table["table_name"]
            if not _is_safe_msg_table_name(name):
                partial = True
                continue
            try:
                snapshot = Path(table["db_path"]).resolve().as_uri() + "?mode=ro"
                with closing(sqlite3.connect(snapshot, uri=True, timeout=3)) as connection:
                    sender_ids = _load_name2id_maps(connection)
                    own_ids = [identifier for identifier, username in sender_ids.items() if username == owner]
                    if not own_ids:
                        partial = partial or not sender_ids
                        continue
                    placeholders = ",".join("?" for _ in own_ids)
                    where = " AND ".join([*filters, f"real_sender_id IN ({placeholders})"])
                    rows = connection.execute(
                        f"SELECT create_time, message_content, WCDB_CT_message_content FROM [{name}] "
                        f"WHERE {where} ORDER BY create_time DESC, local_id DESC LIMIT ?",
                        (*parameters, *own_ids, PER_CHAT * 2),
                    )
                    for stamp, content, content_type in rows:
                        text = decompress_content(content, content_type)
                        if not isinstance(text, str):
                            continue
                        if ctx["is_group"]:
                            text = text.removeprefix(owner + ":\n")
                        text = text.strip()
                        if text and "\ufffd" not in text:
                            entries.add((stamp, text[:1200]))
            except (OSError, sqlite3.Error, ValueError):
                partial = True
        if entries:
            chat_samples.append([text for _, text in sorted(entries, reverse=True)[:PER_CHAT]])
    return {"chatSamples": chat_samples, "partial": partial}


def readable_text(content, content_type):
    text = decompress_content(content, content_type)
    return text.strip() if isinstance(text, str) and "\ufffd" not in text else ""


def recent_reply_turns(connection, table, senders, owner, chat, limit):
    roles = {owner: "self", chat: "customer"}
    allowed = {sender_id: roles[username] for sender_id, username in senders.items() if username in roles}
    if not allowed:
        return []
    placeholders = ",".join("?" for _ in allowed)
    rows = connection.execute(
        f"SELECT create_time, local_id, real_sender_id, message_content, WCDB_CT_message_content FROM [{table}] "
        f"WHERE local_type=1 AND real_sender_id IN ({placeholders}) "
        "ORDER BY create_time DESC, local_id DESC LIMIT ?",
        (*allowed, limit + 1),
    )
    turns = []
    for stamp, local_id, sender_id, content, content_type in rows:
        text = mask_history_text(readable_text(content, content_type))[:500]
        if text:
            turns.append((stamp, local_id, allowed[sender_id], text))
    return turns


def scoped_background_sessions(contacts, sessions, targets, test_name=""):
    """Read session summaries only after resolving explicitly configured contacts."""
    direct, aliases = set(), set()
    for item in targets:
        identifier = item.get("id", "") if isinstance(item, dict) else ""
        match = re.fullmatch(r"uia:([A-Za-z0-9_-]{1,60}):([A-Za-z0-9_-]{1,60})", identifier)
        if match:
            aliases.add(match[2].casefold())
        elif isinstance(identifier, str) and identifier:
            direct.add(identifier)
    resolved = set(direct)
    # Only retrieve contact rows matching configured aliases, IDs, or the explicit setup target.
    matches = {}
    for alias in aliases:
        rows = contacts.execute("SELECT username FROM contact WHERE alias = ? COLLATE NOCASE OR "
                                "username = ? COLLATE NOCASE", (alias, alias)).fetchall()
        names = {row[0] for row in rows if isinstance(row[0], str)}
        if len(names) == 1:
            matches[alias] = next(iter(names))
    resolved.update(matches.values())
    if isinstance(test_name, str) and test_name.strip():
        names = {row[0] for row in contacts.execute(
            "SELECT username FROM contact WHERE remark = ? COLLATE NOCASE OR nick_name = ? COLLATE NOCASE",
            (test_name.strip(), test_name.strip())) if isinstance(row[0], str)}
        if len(names) == 1:
            resolved.update(names)
    resolved = {name for name in resolved if "@chatroom" not in name and not name.startswith("gh_")
                and name not in SYSTEM_CONTACTS}
    result = []
    # Chunk large configured lists below SQLite's parameter limit.
    names = sorted(resolved)
    for start in range(0, len(names), 400):
        chunk = names[start:start + 400]
        placeholders = ",".join("?" for _ in chunk)
        rows = sessions.execute("SELECT username, summary, last_timestamp, last_msg_type FROM SessionTable "
                                f"WHERE username IN ({placeholders}) AND last_timestamp > 0", chunk)
        for username, summary, stamp, msg_type in rows:
            if isinstance(summary, bytes):
                summary = decompress_content(summary, 4) or ""
            if isinstance(summary, str) and ":\n" in summary:
                summary = summary.split(":\n", 1)[1]
            result.append({"username": username, "is_group": False, "timestamp": stamp,
                           "last_message": str(summary or ""), "msg_type": format_msg_type(msg_type)})
    return sorted(result, key=lambda row: row["timestamp"], reverse=True)


def read_scoped_background_sessions(config_path, selection):
    app = AppContext(config_path)
    read_source_identity(app, selection["owner"])
    session_path = app.cache.get("session/session.db")
    if not session_path:
        raise ValueError("WeChat session database unavailable")
    with contact_snapshot(app) as contacts, closing(sqlite3.connect(Path(session_path).resolve().as_uri() + "?mode=ro", uri=True)) as sessions:
        return scoped_background_sessions(contacts, sessions, selection.get("targets", []), selection.get("testName", ""))


def matching_private_groups(connection, owner, customer, adviser):
    """Find groups containing the three verified accounts without reading group chats."""
    people = []
    for identifier in (owner, customer, adviser):
        if not isinstance(identifier, str) or not identifier or identifier.endswith("@chatroom"):
            return {"status": "unavailable"}
        match = re.fullmatch(r"uia:([A-Za-z0-9_-]{1,60}):([A-Za-z0-9_-]{1,60})", identifier)
        lookup = match[2] if match else identifier
        rows = connection.execute("SELECT DISTINCT id FROM contact WHERE username = ? COLLATE NOCASE "
                                  "OR alias = ? COLLATE NOCASE", (lookup, lookup)).fetchall()
        if len(rows) != 1:
            return {"status": "unavailable"}
        people.append(rows[0][0])
    if len(set(people)) != 3:
        return {"status": "unavailable"}
    rows = connection.execute(
        "SELECT g.username, COALESCE(NULLIF(g.remark,''), NULLIF(g.nick_name,''), g.username), COUNT(DISTINCT m.member_id) "
        "FROM contact g JOIN chat_room r ON r.username=g.username "
        "JOIN chatroom_member m ON m.room_id=g.id "
        "WHERE g.username LIKE '%@chatroom' AND g.delete_flag=0 "
        "GROUP BY g.id HAVING COUNT(DISTINCT CASE WHEN m.member_id IN (?,?,?) THEN m.member_id END)=3 LIMIT 2", people
    ).fetchall()
    if not rows:
        # The local database may not yet contain a newly created group.
        return {"status": "not-found"}
    if len(rows) != 1:
        return {"status": "ambiguous"}
    # Members alone do not prove this is the group from a particular creation attempt.
    return {"status": "candidate", "groupId": rows[0][0], "groupName": rows[0][1], "memberCount": rows[0][2]}


def read_matching_private_groups(config_path, selection):
    app = AppContext(config_path)
    with contact_snapshot(app) as connection:
        source = source_identity(app, connection)
        if source["profile"] != selection["owner"]:
            raise ContactDirectoryError("本机只读资料与当前微信账号不一致。")
        return matching_private_groups(connection, source["profile"], selection["customer"], selection["adviser"])


def unnamed_group_title_is_unique(connection, group_id, identities, title):
    """Corroborate a default title; never equate matching members with creation."""
    if len(identities) != 3 or not isinstance(title, str) or not title.strip():
        return False
    names = []
    for identity in identities[1:]:
        row = connection.execute("SELECT remark,nick_name FROM contact WHERE id=? AND delete_flag=0", (identity,)).fetchone()
        options = {value.strip() for value in row or () if isinstance(value, str) and value.strip()}
        names.append(options)
    pairs = [(customer, adviser) for customer in names[0] for adviser in names[1]
             if customer != adviser and title in (customer + '、' + adviser, adviser + '、' + customer)]
    if len(pairs) != 1:
        return False
    # The WeChat search by title must not identify multiple groups, including
    # another unnamed group with the same visible member names. A duplicate
    # contact name alone is not a collision when no such group exists.
    explicitly_named = connection.execute("SELECT count(*) FROM contact WHERE delete_flag=0 "
        "AND username LIKE '%@chatroom' AND (remark=? OR nick_name=?)", (title, title)).fetchone()[0]
    customer_name, adviser_name = pairs[0]
    unnamed = connection.execute(
        "SELECT g.username,COUNT(DISTINCT m.member_id) FROM contact g JOIN chat_room r ON r.username=g.username "
        "JOIN chatroom_member m ON m.room_id=g.id JOIN contact member ON member.id=m.member_id "
        "WHERE g.delete_flag=0 AND g.username LIKE '%@chatroom' "
        "AND COALESCE(g.remark,'')='' AND COALESCE(g.nick_name,'')='' GROUP BY g.id "
        "HAVING COUNT(DISTINCT m.member_id)>=3 "
        "AND COUNT(DISTINCT CASE WHEN m.member_id=? THEN m.member_id END)=1 "
        "AND COUNT(DISTINCT CASE WHEN member.delete_flag=0 AND (member.remark=? OR member.nick_name=?) "
        "THEN m.member_id END)>=1 "
        "AND COUNT(DISTINCT CASE WHEN member.delete_flag=0 AND (member.remark=? OR member.nick_name=?) "
        "THEN m.member_id END)>=1 LIMIT 2",
        (identities[0], customer_name, customer_name, adviser_name, adviser_name)).fetchall()
    return explicitly_named == 0 and len(unnamed) == 1 and unnamed[0] == (group_id, 3)


def recorded_group_identity(connection, owner, customer, adviser, receipt, group_name, state, baseline,
                            requested_name=None):
    """Find a possible new group for a completed creation; cached data is not proof."""
    if (state != "completed" or not isinstance(baseline, list)
            or any(not isinstance(item, str) or not item.endswith("@chatroom") for item in baseline)
            or not isinstance(receipt, str) or not re.fullmatch(r"[a-f0-9]{32}", receipt)
            or not isinstance(group_name, str) or not group_name.strip()
            or (requested_name is not None and (not isinstance(requested_name, str) or not requested_name.strip()))):
        return {"status": "unavailable", "reason": "invalid-record"}
    identities = []
    for role, identifier in zip(("owner", "customer", "adviser"), (owner, customer, adviser)):
        if not isinstance(identifier, str) or not identifier:
            return {"status": "unavailable", "reason": role + "-identity"}
        native = re.fullmatch(r"uia:([A-Za-z0-9_-]{1,60}):([A-Za-z0-9_-]{1,60})", identifier)
        key = native[2] if native else identifier
        rows = connection.execute("SELECT DISTINCT id FROM contact WHERE username=? COLLATE NOCASE "
                                  "OR alias=? COLLATE NOCASE", (key, key)).fetchall()
        if len(rows) != 1:
            return {"status": "unavailable", "reason": role + "-identity"}
        identities.append(rows[0][0])
    if len(set(identities)) != 3:
        return {"status": "unavailable", "reason": "duplicate-identities"}
    candidates = connection.execute(
        "SELECT g.username FROM contact g JOIN chat_room r ON r.username=g.username "
        "JOIN chatroom_member m ON m.room_id=g.id "
        "WHERE g.delete_flag=0 AND g.username LIKE '%@chatroom' "
        "AND (g.remark IN (?,?) OR g.nick_name IN (?,?)) "
        "GROUP BY g.id HAVING COUNT(DISTINCT CASE WHEN m.member_id IN (?,?,?) THEN m.member_id END)=3 LIMIT 20001",
        (group_name, requested_name or group_name, group_name, requested_name or group_name, *identities)).fetchall()
    if len(candidates) > 20000:
        return {"status": "unavailable", "reason": "too-many-groups"}
    fresh = [row[0] for row in candidates if row[0] not in baseline]
    if len(fresh) > 1:
        return {"status": "ambiguous"}
    if not fresh:
        if candidates:
            return {"status": "preexisting"}
        unnamed = connection.execute("SELECT g.username FROM contact g JOIN chat_room r ON r.username=g.username "
            "JOIN chatroom_member m ON m.room_id=g.id WHERE g.delete_flag=0 AND g.username LIKE '%@chatroom' "
            "AND COALESCE(g.remark,'')='' AND COALESCE(g.nick_name,'')='' GROUP BY g.id "
            "HAVING COUNT(DISTINCT m.member_id)=3 AND "
            "COUNT(DISTINCT CASE WHEN m.member_id IN (?,?,?) THEN m.member_id END)=3 LIMIT 20001", identities).fetchall()
        new_unnamed = [row[0] for row in unnamed if row[0] not in baseline]
        if len(new_unnamed) > 1:
            return {"status": "ambiguous"}
        if len(new_unnamed) == 1:
            if unnamed_group_title_is_unique(connection, new_unnamed[0], identities, group_name):
                return {"status": "candidate", "groupId": new_unnamed[0]}
            return {"status": "unavailable", "reason": "default-title-unverified"}
        named = connection.execute(
            "SELECT 1 FROM contact WHERE delete_flag=0 AND username LIKE '%@chatroom' "
            "AND (remark IN (?,?) OR nick_name IN (?,?)) LIMIT 1",
            (group_name, requested_name or group_name, group_name, requested_name or group_name)).fetchone()
        return {"status": "unavailable", "reason": "members-not-matched" if named else "name-not-cached"}
    # A cache can be delayed; this is evidence for local verification, not definitive proof.
    return {"status": "candidate", "groupId": fresh[0]}


def recorded_group_exists(connection, group_id, owner=None, customer=None, adviser=None, invite_check=False,
                          recorded_name=None):
    """Check the saved ID without opening a conversation or inferring by name."""
    if not isinstance(group_id, str) or not re.fullmatch(r"[A-Za-z0-9_-]{1,128}@chatroom", group_id):
        return {"status": "unavailable"}
    row = connection.execute("SELECT 1 FROM contact WHERE username=? AND delete_flag=0 LIMIT 1", (group_id,)).fetchone()
    # An absent row is not proof the group was deleted: local snapshots may be stale.
    if not row:
        return {"status": "not-found"}
    if owner is None and customer is None and adviser is None:
        return {"status": "present"}
    identities = []
    for identifier in (owner, customer, adviser):
        if not isinstance(identifier, str) or not identifier:
            return {"status": "unavailable"}
        native = re.fullmatch(r"uia:([A-Za-z0-9_-]{1,60}):([A-Za-z0-9_-]{1,60})", identifier)
        key = native[2] if native else identifier
        matches = connection.execute("SELECT DISTINCT id FROM contact WHERE username=? COLLATE NOCASE "
                                     "OR alias=? COLLATE NOCASE", (key, key)).fetchall()
        if len(matches) != 1:
            return {"status": "unavailable"}
        identities.append(matches[0][0])
    if len(set(identities)) != 3:
        return {"status": "unavailable"}
    room = connection.execute("SELECT 1 FROM chat_room WHERE username=? LIMIT 1", (group_id,)).fetchone()
    if not room:
        return {"status": "unavailable"}
    rows = connection.execute(
        "SELECT DISTINCT m.member_id FROM contact g JOIN chatroom_member m ON m.room_id=g.id "
        "WHERE g.username=? AND g.delete_flag=0 AND m.member_id IN (?,?,?)",
        (group_id, *identities)).fetchall()
    present = {row[0] for row in rows}
    members = dict(zip(("owner", "customer", "adviser"), (identity in present for identity in identities)))
    result = {"status": "present", "membersVerified": all(members.values()), "members": members}
    if invite_check:
        group = connection.execute("SELECT remark,nick_name FROM contact WHERE username=? AND delete_flag=0",
                                   (group_id,)).fetchone()
        name = (group[0] or group[1] or "").strip() if group else ""
        customer_row = connection.execute("SELECT remark,nick_name,alias FROM contact WHERE id=?", (identities[1],)).fetchone()
        customer_name = (customer_row[0] or customer_row[1] or "").strip() if customer_row else ""
        customer_alias = (customer_row[2] or "").strip() if customer_row else ""
        group_count = connection.execute(
            "SELECT count(*) FROM contact WHERE delete_flag=0 AND username LIKE '%@chatroom' "
            "AND CASE WHEN COALESCE(remark,'')!='' THEN remark ELSE nick_name END=?", (name,)).fetchone()[0]
        if not name and recorded_name and all(members.values()) and unnamed_group_title_is_unique(
                connection, group_id, identities, recorded_name):
            name, group_count = recorded_name, 1
        alias_count = connection.execute(
            "SELECT count(*) FROM contact WHERE delete_flag=0 AND alias=? COLLATE NOCASE", (customer_alias,)).fetchone()[0]
        result.update(groupName=name, groupNameUnique=bool(name and group_count == 1), customerName=customer_name, customerAlias=customer_alias,
                      inviteSafe=bool(name and customer_name and customer_alias and group_count == 1 and alias_count == 1
                                      and members["owner"] and members["adviser"] and not members["customer"]))
    return result


def read_group_identity_data(config_path, selection):
    app = AppContext(config_path)
    with contact_snapshot(app) as connection:
        source = source_identity(app, connection)
        if source["profile"] != selection["owner"]:
            raise ContactDirectoryError("本机只读资料与当前微信账号不一致。")
        if selection["mode"] == "group-identity":
            return recorded_group_identity(connection, source["profile"], selection["customer"], selection["adviser"],
                                           selection["receipt"], selection["groupName"], "completed", selection["baseline"],
                                           selection.get("requestedName"))
        if selection["mode"] == "group-id-check":
            return recorded_group_exists(connection, selection.get("groupId"), selection.get("owner"),
                                         selection.get("customer"), selection.get("adviser"),
                                         selection.get("inviteCheck") is True, selection.get("recordedName")) if (
                selection.get("customer") or selection.get("adviser")) else recorded_group_exists(connection, selection.get("groupId"))
        path = app.cache.get("session/session.db")
        if not path:
            return {"status": "unavailable"}
        ids = {row[0] for row in connection.execute("SELECT username FROM contact WHERE username LIKE '%@chatroom'")}
        with closing(sqlite3.connect(Path(path).resolve().as_uri() + "?mode=ro", uri=True, timeout=3)) as sessions:
            ids.update(row[0] for row in sessions.execute("SELECT username FROM SessionTable WHERE username LIKE '%@chatroom'"))
        if len(ids) > 20000 or any(not isinstance(item, str) or not item.endswith("@chatroom") for item in ids):
            return {"status": "unavailable"}
        return {"status": "ready", "groupIds": sorted(ids)}


def latest_incoming_text(config_path, chats, expected_owner, context_chats=(), context_limit=DEFAULT_REPLY_CONTEXT):
    app = AppContext(config_path)
    owner = read_source_identity(app, expected_owner)["profile"]
    result = {}
    context_chats = set(context_chats)
    if type(context_limit) is not int or not MIN_REPLY_CONTEXT <= context_limit <= REPLY_CONTEXT_LIMIT:
        context_limit = DEFAULT_REPLY_CONTEXT
    for chat in chats:
        if chat == owner:
            continue
        context = resolve_chat_context(chat, app.msg_db_keys, app.cache, app.decrypted_dir)
        if not context or context["username"] != chat or context["is_group"] or not context["db_path"]:
            continue
        recent = {}
        turns = set()
        with_context = chat in context_chats
        try:
            for table in _iter_table_contexts(context):
                name = table["table_name"]
                if not _is_safe_msg_table_name(name):
                    raise ValueError("Invalid message table.")
                snapshot = Path(table["db_path"]).resolve().as_uri() + "?mode=ro"
                with closing(sqlite3.connect(snapshot, uri=True, timeout=3)) as connection:
                    rows = connection.execute(
                        f"SELECT create_time, local_id, local_type, real_sender_id, "
                        f"message_content, WCDB_CT_message_content FROM [{name}] "
                        "ORDER BY create_time DESC, local_id DESC LIMIT ?", (MAX_TRAILING_REPLY_IMAGES + 1,)
                    ).fetchall()
                    if not rows:
                        continue
                    senders = _load_name2id_maps(connection)
                    for row in rows:
                        is_customer = senders.get(row[3]) == chat
                        message = (row[2] if is_customer else 0,
                                   readable_text(row[4], row[5]) if is_customer and row[2] == 1 else "")
                        if row[:2] in recent and recent[row[:2]] != message:
                            message = (0, "")
                        recent[row[:2]] = message
                    if with_context:
                        turns.update(recent_reply_turns(connection, name, senders, owner, chat, context_limit))
        except (OSError, sqlite3.Error, ValueError):
            continue
        if recent:
            ordered = sorted(recent, reverse=True)
            latest_stamp = ordered[0][0]
            anchor = ordered[0]
            trailing = 0
            for position in ordered[:MAX_TRAILING_REPLY_IMAGES + 1]:
                anchor = position
                if recent[position][0] != 3:
                    break
                trailing += 1
            text = recent[anchor][1]
            result[chat] = {"timestamp": anchor[0], "text": text, "latestTimestamp": latest_stamp,
                            "trailingImages": trailing}
            if with_context and text:
                current_text = mask_history_text(text)[:500]
                earlier = sorted(turn for turn in turns if turn[:2] < anchor
                                 and (turn[0], turn[2], turn[3]) != (anchor[0], "customer", current_text))
                result[chat]["context"] = [
                    {"role": role, "text": earlier_text, "daysBefore": (anchor[0] - stamp) // 86400}
                    for stamp, _, role, earlier_text in earlier[-context_limit:]
                ]
    return {"messages": result}


def history_page(config_path, selection):
    app = AppContext(config_path)
    owner = read_source_identity(app, selection["owner"])["profile"]
    source_order = sorted(app.msg_db_keys)
    cursor = selection.get("cursor") or {}
    index = cursor.get("source", 0)
    if index >= len(source_order):
        return {"cursor": None, "samples": [], "read": 0, "failed": 0}
    next_source = {"source": index + 1}
    samples = []
    read, failed = 0, 0
    try:
        path = app.cache.get(source_order[index])
        if not path:
            raise OSError("History source unavailable")
        snapshot = Path(path).resolve().as_uri() + "?mode=ro"
        with closing(sqlite3.connect(snapshot, uri=True, timeout=3)) as connection:
            senders = _load_name2id_maps(connection)
            if owner not in senders.values():
                raise ValueError("Cannot identify own messages")
            tables = sorted(_load_search_contexts_from_db(connection, path, {}), key=lambda item: item["table_name"])
            for chat in tables:
                table = chat["table_name"]
                if not _is_safe_msg_table_name(table) or table < cursor.get("table", ""):
                    continue
                resume = table == cursor.get("table")
                preceding = cursor.get("preceding", "") if resume else ""
                after = cursor.get("after", 0) if resume else 0
                try:
                    rows = connection.execute(
                        f"SELECT local_id, real_sender_id, message_content, WCDB_CT_message_content FROM [{table}] "
                        "WHERE local_id > ? AND create_time <= ? AND local_type = 1 ORDER BY local_id LIMIT ?",
                        (after, selection["asOf"], HISTORY_PAGE_ROWS - read),
                    ).fetchall()
                    for after, sender_id, content, content_type in rows:
                        sender = senders.get(sender_id)
                        text = decompress_content(content, content_type) if sender else ""
                        if not isinstance(text, str) or "\ufffd" in text:
                            continue
                        text = mask_history_text(text.removeprefix(sender + ":\n") if sender else text)
                        if text and sender == owner:
                            samples.append([preceding, text[:480]])
                        elif text:
                            preceding = text[:220]
                    read += len(rows)
                    if read >= HISTORY_PAGE_ROWS:
                        return {"cursor": {"source": index, "table": table, "after": after, "preceding": preceding},
                                "samples": samples, "read": read, "failed": failed}
                except (OSError, sqlite3.Error, ValueError):
                    failed += 1
    except (OSError, sqlite3.Error, ValueError):
        failed += 1
    return {"cursor": next_source, "samples": samples, "read": read, "failed": failed}


if __name__ == "__main__":
    try:
        selection = json.loads(sys.stdin.read().lstrip("\ufeff"))
        if selection.get("mode") == "initialize":
            if READER_WINDOWS_MODULES:
                import wechat_cli
                with TemporaryDirectory() as runtime:
                    bundle = Path(runtime) / "reader.zip"
                    bundle.write_bytes(base64.b64decode(READER_WINDOWS_MODULES))
                    wechat_cli.__path__.insert(0, str(bundle) + "/wechat_cli")
                    print(json.dumps(initialize_reader(sys.argv[1], selection["processId"], selection["alias"])))
            else:
                print(json.dumps(initialize_reader(sys.argv[1], selection["processId"], selection["alias"])))
            sys.exit(0)
        config = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
        if not isinstance(config, dict) or not isinstance(config.get("db_dir"), str) or not config["db_dir"].strip():
            raise ContactDirectoryError("请先配置当前微信账号的本机只读资料。")
        if selection.get("mode") in {"learning", "style"} and (history_cache := selection.get("historyCache")):
            DBCache.CACHE_DIR = history_cache
            DBCache.MTIME_FILE = str(Path(history_cache) / "_mtimes.json")
        if selection.get("mode") == "source":
            result = read_source_identity(AppContext(sys.argv[1]))
        elif selection.get("mode") == "background":
            result = latest_incoming_text(sys.argv[1], selection["chats"], selection["owner"],
                                          selection.get("contextChats", []), selection.get("contextLimit", DEFAULT_REPLY_CONTEXT))
        elif selection.get("mode") == "background-sessions":
            result = read_scoped_background_sessions(sys.argv[1], selection)
        elif selection.get("mode") == "group-existing":
            result = read_matching_private_groups(sys.argv[1], selection)
        elif selection.get("mode") in {"group-snapshot", "group-identity", "group-id-check"}:
            result = read_group_identity_data(sys.argv[1], selection)
        elif selection.get("mode") == "learning":
            result = history_page(sys.argv[1], selection)
        elif selection.get("mode") == "tags":
            result = read_contact_tag_catalog(sys.argv[1], selection["owner"])
        elif selection.get("mode") == "moments-groups":
            result = moments_group_directory(sys.argv[1], selection["owner"])
        elif selection.get("mode") == "moments-messages":
            result = moments_group_messages(sys.argv[1], selection["owner"], selection["group"],
                                            selection["after"], selection["since"], selection["limit"])
        elif selection.get("mode") == "moments-materials":
            result = moments_materials(sys.argv[1], selection["owner"], selection["group"],
                                       selection["items"], selection["output"])
        elif selection.get("mode") == "moments-receipt":
            result = moments_receipt(sys.argv[1], selection["owner"], selection["caption"], selection["files"],
                                     selection["since"], selection["visibility"])
        elif selection.get("mode") == "contacts":
            result = search_contact_directory(sys.argv[1], selection["owner"], selection["query"],
                                              exact=selection.get("exact") is True)
        else:
            result = own_replies(sys.argv[1], selection["chats"], selection["days"], selection.get("owner"))
    except ContactDirectoryError as error:
        result = {"error": str(error)}
    except Exception:
        result = {"error": "本机历史资料暂不可读，请检查微信查询工具和账号配置。"}
    print(json.dumps(result, ensure_ascii=False))

