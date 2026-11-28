"""std.mail.send: a message by SMTP over TLS (RF-014, RNF-002); the account comes only from the vault."""

from __future__ import annotations

import mimetypes
import re
import smtplib
import ssl
import sys
from email.message import EmailMessage
from email.utils import make_msgid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.files import resolve
from automatrpa.step import PermanentError, StepContext, TransientError, main

ADDRESS = re.compile(r"^[^@\s<>,;\"]{1,64}@[A-Za-z0-9.-]{1,253}$")
MAX_ATTACHMENTS = 25 * 1024 * 1024


def addresses(ctx: StepContext, name: str) -> list[str]:
    found = [str(a).strip() for a in (ctx.inputs.get(name) or [])]
    for address in found:
        if not ADDRESS.match(address):
            raise PermanentError(f"{address!r} in {name} is not an e-mail address")
    return found


def handle(ctx: StepContext) -> dict[str, object]:
    sender = str(ctx.inputs["sender"]).strip()
    if not ADDRESS.match(sender):
        raise PermanentError("the sender is not an e-mail address")
    to, cc, bcc = addresses(ctx, "to"), addresses(ctx, "cc"), addresses(ctx, "bcc")
    if not to:
        raise PermanentError("the message needs at least one recipient in to")
    subject = str(ctx.inputs["subject"])
    if "\r" in subject or "\n" in subject:
        raise PermanentError("the subject has a line break")
    message = EmailMessage()
    message["From"] = sender
    message["To"] = ", ".join(to)
    if cc:
        message["Cc"] = ", ".join(cc)
    message["Subject"] = subject
    message["Message-ID"] = make_msgid(domain="automatrpa.localdomain")
    message["Auto-Submitted"] = "auto-generated"
    if ctx.inputs.get("html", False):
        message.set_content("This message is in HTML.")
        message.add_alternative(str(ctx.inputs["body"]), subtype="html")
    else:
        message.set_content(str(ctx.inputs["body"]))
    total = 0
    for value in ctx.inputs.get("attachments") or []:
        path = resolve(ctx.work_dir, ctx.allowed_paths, str(value))
        if not path.is_file():
            raise PermanentError(f"the attachment {value} is not a file")
        data = path.read_bytes()
        total += len(data)
        if total > MAX_ATTACHMENTS:
            raise PermanentError(f"the attachments are larger than {MAX_ATTACHMENTS} bytes")
        kind = (mimetypes.guess_type(path.name)[0] or "application/octet-stream").split("/", 1)
        message.add_attachment(data, maintype=kind[0], subtype=kind[1], filename=path.name)

    context = ssl.create_default_context()
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    host, port = str(ctx.inputs["host"]), int(ctx.inputs.get("port", 587))
    timeout = int(ctx.inputs.get("timeout_ms", 30000)) / 1000
    mode = str(ctx.inputs.get("tls", "starttls"))
    if mode not in ("starttls", "implicit"):
        raise PermanentError("tls must be starttls or implicit: the message never goes in clear text (RNF-002)")
    account = ctx.credentials.get("smtp")
    try:
        if mode == "implicit":
            client: smtplib.SMTP = smtplib.SMTP_SSL(
                host, port, timeout=timeout, context=context, local_hostname="automatrpa.localdomain"
            )
        else:
            client = smtplib.SMTP(host, port, timeout=timeout, local_hostname="automatrpa.localdomain")
        with client:
            if mode == "starttls":
                client.ehlo()
                if not client.has_extn("starttls"):
                    raise PermanentError("the server does not offer STARTTLS: the message is not sent in clear text")
                client.starttls(context=context)
                client.ehlo()
            if account is not None:
                client.login(account["username"], account["password"])
            refused = client.send_message(message, to_addrs=[*to, *cc, *bcc])
    except ssl.SSLCertVerificationError as error:
        raise PermanentError(f"the server's TLS certificate is not trusted: {error.verify_message}") from None
    except smtplib.SMTPAuthenticationError:
        raise PermanentError("the server refused the account") from None
    except smtplib.SMTPRecipientsRefused:
        raise PermanentError("the server refused every recipient") from None
    except smtplib.SMTPResponseException as error:
        category = PermanentError if 500 <= error.smtp_code < 600 else TransientError
        raise category(f"the server answered {error.smtp_code}") from None
    except (smtplib.SMTPException, OSError) as error:
        raise TransientError(f"the server cannot be reached: {type(error).__name__}") from None
    if refused:
        ctx.log(f"{len(refused)} recipients were refused", level="warning", refused=len(refused))
    sent = len(to) + len(cc) + len(bcc) - len(refused)
    ctx.log(f"sent to {sent} recipients", recipients=sent)
    return {"recipients": sent, "message_id": str(message["Message-ID"])}


if __name__ == "__main__":
    main(handle)
