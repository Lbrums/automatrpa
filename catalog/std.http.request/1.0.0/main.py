"""std.http.request: an HTTP request of the standard library (RF-014, CA-014.2)."""

from __future__ import annotations

import base64
import json
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.files import resolve
from automatrpa.step import PermanentError, StepContext, TransientError, main

METHODS = ("GET", "POST", "PUT", "PATCH", "DELETE")
MAX_INLINE = 1024 * 1024
MAX_FILE = 1024 * 1024 * 1024


def tls_context(ctx: StepContext) -> ssl.SSLContext:
    """Certificates checked by default against the system's trust and the host name (CA-014.2); TLS 1.2 or later."""
    context = ssl.create_default_context()
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    if ctx.inputs.get("insecure_skip_tls_verify", False):
        ctx.log("TLS certificate verification is off for this request (insecure_skip_tls_verify)", level="warning")
        context.check_hostname = False
        context.verify_mode = ssl.CERT_NONE
    return context


def authorization(ctx: StepContext, context: ssl.SSLContext, timeout: float) -> str | None:
    mode = str(ctx.inputs.get("auth", "none"))
    if mode == "none":
        return None
    credential = ctx.credentials.get("auth")
    if credential is None:
        raise PermanentError(f"auth {mode} needs the credential auth")
    if not str(ctx.inputs["url"]).startswith("https://"):
        raise PermanentError("a credential is sent only over https:// (RNF-002)")
    if mode == "basic" and credential.kind == "username_password":
        pair = f"{credential['username']}:{credential['password']}".encode()
        return "Basic " + base64.b64encode(pair).decode("ascii")
    if mode == "token" and credential.kind == "token":
        return "Bearer " + credential["token"]
    if mode == "oauth2_client_credentials" and credential.kind == "oauth_client":
        fields = {"grant_type": "client_credentials"}
        if credential.get("scope"):
            fields["scope"] = credential["scope"]
        pair = (
            f"{urllib.parse.quote(credential['client_id'])}:{urllib.parse.quote(credential['client_secret'])}".encode()
        )
        if not str(credential["token_url"]).startswith("https://"):
            raise PermanentError("the token_url of the credential must start with https:// (RNF-002)")
        token_request = urllib.request.Request(  # noqa: S310 - the scheme is checked just above
            credential["token_url"],
            data=urllib.parse.urlencode(fields).encode(),
            headers={
                "Authorization": "Basic " + base64.b64encode(pair).decode("ascii"),
                "Content-Type": "application/x-www-form-urlencoded",
                "Accept": "application/json",
            },
            method="POST",
        )
        status, _, body = send(token_request, context, timeout, MAX_INLINE)
        if status >= 400:
            raise PermanentError(f"the token endpoint answered {status}")
        try:
            token = json.loads(body)["access_token"]
        except (ValueError, KeyError, TypeError):
            raise PermanentError("the token endpoint gave no access_token") from None
        return "Bearer " + str(token)
    raise PermanentError(f"auth {mode} does not fit a credential of kind {credential.kind}")


def body(ctx: StepContext) -> tuple[bytes | None, str | None]:
    given = [name for name in ("json", "form", "multipart", "text", "file") if ctx.inputs.get(name) is not None]
    if ctx.inputs.get("multipart_files") and "multipart" not in given:
        given.append("multipart")
    if len(given) > 1:
        raise PermanentError("give one body: " + ", ".join(given))
    if not given:
        return None, None
    kind = given[0]
    content_type = ctx.inputs.get("content_type")
    if kind == "json":
        return json.dumps(ctx.inputs["json"], ensure_ascii=False).encode(), "application/json"
    if kind == "form":
        return urllib.parse.urlencode(
            {k: str(v) for k, v in ctx.inputs["form"].items()}
        ).encode(), "application/x-www-form-urlencoded"
    if kind == "text":
        return str(ctx.inputs["text"]).encode(), str(content_type or "text/plain; charset=utf-8")
    if kind == "file":
        path = resolve(ctx.work_dir, ctx.allowed_paths, str(ctx.inputs["file"]))
        if not path.is_file():
            raise PermanentError(f"{ctx.inputs['file']} is not a file")
        return path.read_bytes(), str(content_type or "application/octet-stream")
    boundary = uuid.uuid4().hex
    parts: list[bytes] = []
    for name, value in (ctx.inputs.get("multipart") or {}).items():
        parts.append(
            f'--{boundary}\r\nContent-Disposition: form-data; name="{quoted(name)}"\r\n\r\n{value}\r\n'.encode()
        )
    for name, value in (ctx.inputs.get("multipart_files") or {}).items():
        path = resolve(ctx.work_dir, ctx.allowed_paths, str(value))
        if not path.is_file():
            raise PermanentError(f"{value} is not a file")
        head = (
            f'--{boundary}\r\nContent-Disposition: form-data; name="{quoted(name)}"; filename="{quoted(path.name)}"\r\n'
            "Content-Type: application/octet-stream\r\n\r\n"
        )
        parts.append(head.encode() + path.read_bytes() + b"\r\n")
    parts.append(f"--{boundary}--\r\n".encode())
    return b"".join(parts), f"multipart/form-data; boundary={boundary}"


class Redirects(urllib.request.HTTPRedirectHandler):
    """Follows redirects over http and https only, and never carries the credential to another origin or down
    from https to http."""

    def redirect_request(  # type: ignore[override]
        self, req: urllib.request.Request, fp: Any, code: int, msg: str, headers: Any, newurl: str
    ) -> urllib.request.Request | None:
        old, new = urllib.parse.urlsplit(req.full_url), urllib.parse.urlsplit(newurl)
        if new.scheme not in ("http", "https"):
            raise PermanentError(f"the server redirected to a {new.scheme or 'relative'} address")
        if old.scheme == "https" and new.scheme == "http" and req.has_header("Authorization"):
            raise PermanentError("the server redirected a request with a credential from https to http")
        follow = super().redirect_request(req, fp, code, msg, headers, newurl)
        if follow is not None and (old.scheme, old.netloc) != (new.scheme, new.netloc):
            follow.remove_header("Authorization")
        return follow


def quoted(text: str) -> str:
    if any(c in text for c in '"\r\n'):
        raise PermanentError("a multipart name has a quote or a line break")
    return text


def send(
    request: urllib.request.Request, context: ssl.SSLContext, timeout: float, limit: int
) -> tuple[int, dict[str, str], bytes]:
    opener = urllib.request.build_opener(urllib.request.HTTPSHandler(context=context), Redirects())
    try:
        with opener.open(request, timeout=timeout) as answer:
            status, headers, data = answer.status, dict(answer.headers.items()), answer.read(limit + 1)
    except urllib.error.HTTPError as error:
        status, headers, data = error.code, dict(error.headers.items()), error.read(limit + 1)
    except urllib.error.URLError as error:
        if isinstance(error.reason, ssl.SSLCertVerificationError):
            raise PermanentError(
                f"the server's TLS certificate is not trusted: {error.reason.verify_message}"
            ) from None
        if isinstance(error.reason, ssl.SSLError):
            raise PermanentError(f"the TLS connection failed: {error.reason.reason}") from None
        raise TransientError(f"the server cannot be reached: {error.reason}") from None
    except (TimeoutError, OSError) as error:
        raise TransientError(f"the server cannot be reached: {type(error).__name__}") from None
    if len(data) > limit:
        raise PermanentError(f"the answer is larger than {limit} bytes")
    return status, headers, data


def handle(ctx: StepContext) -> dict[str, object]:
    method = str(ctx.inputs.get("method", "GET")).upper()
    if method not in METHODS:
        raise PermanentError("the method must be one of " + ", ".join(METHODS))
    url = str(ctx.inputs["url"])
    if not url.startswith(("http://", "https://")):
        raise PermanentError("the url must start with http:// or https://")
    if ctx.inputs.get("query"):
        url += ("&" if "?" in url else "?") + urllib.parse.urlencode(
            {k: str(v) for k, v in ctx.inputs["query"].items()}
        )
    timeout = int(ctx.inputs.get("timeout_ms", 30000)) / 1000
    context = tls_context(ctx)
    data, content_type = body(ctx)
    headers = {str(k): str(v) for k, v in (ctx.inputs.get("headers") or {}).items()}
    if any("\r" in k + v or "\n" in k + v for k, v in headers.items()):
        raise PermanentError("a header has a line break")
    if content_type and not any(k.lower() == "content-type" for k in headers):
        headers["Content-Type"] = content_type
    if (token := authorization(ctx, context, timeout)) is not None:
        headers["Authorization"] = token
    mode = str(ctx.inputs.get("response", "json"))
    if mode not in ("json", "text", "file"):
        raise PermanentError("response must be json, text or file")
    request = urllib.request.Request(url, data=data, headers=headers, method=method)  # noqa: S310 - checked above
    status, answer_headers, content = send(request, context, timeout, MAX_FILE if mode == "file" else MAX_INLINE)
    ctx.log(f"{method} answered {status}", status=status)
    if status >= 400 and ctx.inputs.get("fail_on_status", True):
        category = TransientError if status >= 500 or status == 429 else PermanentError
        raise category(f"the server answered {status}")
    outputs: dict[str, object] = {"status": status, "headers": answer_headers}
    if mode == "file":
        target = str(ctx.inputs.get("response_file", "response.bin"))
        path = ctx.path(target)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)
        outputs["file"] = ctx.artifact(target, media_type=answer_headers.get("Content-Type"))
        return outputs
    charset = "utf-8"
    for piece in answer_headers.get("Content-Type", "").split(";"):
        if piece.strip().lower().startswith("charset="):
            charset = piece.split("=", 1)[1].strip().strip('"')
    try:
        text = content.decode(charset)
    except (LookupError, UnicodeDecodeError):
        raise PermanentError(f"the answer is not valid {charset} text") from None
    outputs["text"] = text
    if mode == "json" and text.strip():
        try:
            document: Any = json.loads(text)
        except ValueError:
            raise PermanentError("the answer is not JSON") from None
        if isinstance(document, dict):
            outputs["json"] = document
        elif isinstance(document, list) and all(isinstance(item, dict) for item in document):
            outputs["items"] = document
        else:
            outputs["json"] = {"value": document}
    return outputs


if __name__ == "__main__":
    main(handle)
