"""std.sql.postgresql: one SQL statement on a PostgreSQL database (RF-014, CA-014.3, DEC-40).

The connection always goes over TLS 1.2 or later with the server's certificate and name checked (RNF-002), with
the account of the vault (RF-011). The statement goes in the extended protocol, so it is one statement and its
values travel apart from the text as bound parameters: an input value is data, never a command. A query runs in
a read-only transaction; a command is committed. The driver, pg8000, comes from the homologated catalog."""

from __future__ import annotations

import socket
import ssl
import sys
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.sql import cell, mode, parameters
from automatrpa.step import PermanentError, StepContext, TransientError, main

# SQLSTATE classes a new attempt may clear: connection failures, serialization failures and deadlocks, lack of
# resources, an operator intervention such as a server shutting down.
TRANSIENT_STATES = ("08", "40001", "40P01", "53", "57P")
MAX_ROWS = 1_000_000


def tls_context(ca_pem: str | None) -> ssl.SSLContext:
    context = ssl.create_default_context(cadata=ca_pem) if ca_pem else ssl.create_default_context()
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.check_hostname = True
    context.verify_mode = ssl.CERT_REQUIRED
    return context


def failure(error: Exception) -> Exception:
    details: Any = error.args[0] if error.args and isinstance(error.args[0], dict) else {}
    state = str(details.get("C", ""))
    message = str(details.get("M", "")) or type(error).__name__
    text = f"the database refused the statement: {message} (SQLSTATE {state})" if state else str(message)
    if state.startswith("28"):
        return PermanentError(f"the database refused the account (SQLSTATE {state})")
    if state.startswith(TRANSIENT_STATES):
        return TransientError(text)
    return PermanentError(text)


def handle(ctx: StepContext) -> dict[str, object]:
    import pg8000.native  # the catalog's driver (RF-024); imported here so a missing one fails as a step error

    statement = str(ctx.inputs["statement"]).strip()
    if not statement:
        raise PermanentError("the statement is empty")
    values = parameters(ctx.inputs.get("parameters"))
    kind = mode(ctx.inputs.get("mode"))
    limit = int(ctx.inputs.get("max_rows", 100000))
    if not 1 <= limit <= MAX_ROWS:
        raise PermanentError(f"max_rows is from 1 to {MAX_ROWS}")
    timeout_ms = int(ctx.inputs.get("timeout_ms", 30000))
    account = ctx.credentials.get("database")
    if account is None:
        raise PermanentError("the step needs the database credential")
    ca = ctx.inputs.get("ca_certificate_pem")
    try:
        context = tls_context(str(ca) if ca else None)
    except ssl.SSLError:
        raise PermanentError("ca_certificate_pem is not a PEM certificate") from None
    try:
        statement_text, make_values = pg8000.native.to_statement(statement)
        bound = make_values(values)
    except KeyError as missing:
        raise PermanentError(f"the statement names :{missing.args[0]}, which is not in parameters") from None
    try:
        connection = pg8000.native.Connection(
            user=account["username"],
            password=account["password"],
            host=str(ctx.inputs["host"]),
            port=int(ctx.inputs.get("port", 5432)),
            database=str(ctx.inputs["database"]),
            ssl_context=context,
            timeout=timeout_ms / 1000 + 5,
            application_name="automatrpa",
            startup_params={"statement_timeout": str(timeout_ms)},
        )
    except ssl.SSLCertVerificationError as error:
        raise PermanentError(f"the server's TLS certificate is not trusted: {error.verify_message}") from None
    except pg8000.native.DatabaseError as error:
        raise failure(error) from None
    except (OSError, pg8000.native.InterfaceError) as error:
        raise TransientError(f"the database cannot be reached: {type(error).__name__}") from None
    try:
        connection.run("START TRANSACTION READ ONLY" if kind == "query" else "START TRANSACTION")
        # Extended protocol even without parameters: one statement only, never a list of them.
        result = connection.execute_unnamed(statement_text, bound, oids=())
        names = [str(column["name"]) for column in result.columns or []]
        found = result.rows or []
        if kind == "query" and len(found) > limit:
            raise PermanentError(f"the query gives more than {limit} rows")
        connection.run("ROLLBACK" if kind == "query" else "COMMIT")
    except pg8000.native.DatabaseError as error:
        raise failure(error) from None
    except (OSError, socket.timeout, pg8000.native.InterfaceError) as error:
        raise TransientError(f"the connection to the database broke: {type(error).__name__}") from None
    finally:
        try:
            connection.close()
        except Exception:  # noqa: BLE001 - closing a broken connection changes nothing of the outcome
            pass
    if kind == "command":
        affected = max(int(result.row_count or 0), 0)
        ctx.log(f"the command affected {affected} rows", rows=affected)
        return {"columns": names, "rows": [], "row_count": 0, "rows_affected": affected}
    rows = [{name: cell(value, name) for name, value in zip(names, row, strict=True)} for row in found]
    ctx.log(f"the query gave {len(rows)} rows", rows=len(rows))
    return {"columns": names, "rows": rows, "row_count": len(rows), "rows_affected": 0}


if __name__ == "__main__":
    main(handle)
