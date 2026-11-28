"""std.sql.sqlserver: one SQL statement on a SQL Server database (RF-014, CA-014.3, DEC-40).

The connection is always encrypted, login and data, with the server's certificate checked against the CA given
and its name against the host (RNF-002), with the account of the vault (RF-011). The values travel as bound
parameters of sp_executesql, never written into the text: an input value is data, never a command. A query runs
in a transaction rolled back at the end; a command is committed. The drivers, python-tds and pyOpenSSL, come from
the homologated catalog."""

from __future__ import annotations

import socket
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.sql import cell, mode, parameters, pyformat
from automatrpa.step import PermanentError, StepContext, TransientError, main

# Errors a new attempt may clear: deadlock victim, lock timeout, the database being restored or failed over,
# a query timeout and the connection dropping.
TRANSIENT_NUMBERS = {-2, 1205, 1222, 4060, 40197, 40501, 40613, 49918, 49919, 49920}
LOGIN_FAILED = {18456, 18452, 18486, 18487, 18488}
MAX_ROWS = 1_000_000


def failure(error: Exception) -> Exception:
    number = int(getattr(error, "number", 0) or 0)
    message = str(getattr(error, "message", "") or error) or type(error).__name__
    if number in LOGIN_FAILED:
        return PermanentError(f"the database refused the account (error {number})")
    text = f"the database refused the statement: {message} (error {number})"
    return TransientError(text) if number in TRANSIENT_NUMBERS else PermanentError(text)


def handle(ctx: StepContext) -> dict[str, object]:
    import pytds  # the catalog's driver (RF-024); imported here so a missing one fails as a step error

    statement = str(ctx.inputs["statement"]).strip()
    if not statement:
        raise PermanentError("the statement is empty")
    values = parameters(ctx.inputs.get("parameters"))
    text = pyformat(statement, values)
    kind = mode(ctx.inputs.get("mode"))
    limit = int(ctx.inputs.get("max_rows", 100000))
    if not 1 <= limit <= MAX_ROWS:
        raise PermanentError(f"max_rows is from 1 to {MAX_ROWS}")
    timeout_s = max(int(ctx.inputs.get("timeout_ms", 30000)) // 1000, 1)
    account = ctx.credentials.get("database")
    if account is None:
        raise PermanentError("the step needs the database credential")
    ca = str(ctx.inputs.get("ca_certificate_pem") or "")
    if "-----BEGIN CERTIFICATE-----" not in ca:
        raise PermanentError("ca_certificate_pem is the PEM of the CA that signed the server's certificate")
    # The driver reads the CA from a file: it stays in the attempt directory, which the agent deletes.
    ca_file = Path(ctx.work_dir) / "sqlserver-ca.pem"
    ca_file.write_text(ca, encoding="ascii")
    try:
        connection = pytds.connect(
            dsn=str(ctx.inputs["host"]),
            port=int(ctx.inputs.get("port", 1433)),
            database=str(ctx.inputs["database"]),
            user=account["username"],
            password=account["password"],
            cafile=str(ca_file),
            validate_host=True,
            enc_login_only=False,
            autocommit=False,
            timeout=timeout_s,
            login_timeout=min(timeout_s, 30),
            appname="automatrpa",
        )
    except pytds.LoginError as error:
        raise failure(error) from None
    except pytds.DatabaseError as error:
        raise failure(error) from None
    except (OSError, socket.timeout, pytds.InterfaceError) as error:
        raise TransientError(f"the database cannot be reached: {type(error).__name__}") from None
    except Exception as error:  # noqa: BLE001 - the TLS layer raises its own types (pyOpenSSL)
        raise PermanentError(f"the TLS connection to the database failed: {type(error).__name__}") from None
    try:
        cursor = connection.cursor()
        # Always a parameter dictionary, even empty: the text then always goes through sp_executesql.
        cursor.execute(text, values)
        names = [str(column[0]) for column in cursor.description or []]
        found = cursor.fetchmany(limit + 1) if names else []
        if kind == "query" and len(found) > limit:
            raise PermanentError(f"the query gives more than {limit} rows")
        affected = max(int(cursor.rowcount or 0), 0)
        if kind == "query":
            connection.rollback()
        else:
            connection.commit()
    except pytds.DatabaseError as error:
        raise failure(error) from None
    except (OSError, socket.timeout, pytds.InterfaceError) as error:
        raise TransientError(f"the connection to the database broke: {type(error).__name__}") from None
    finally:
        try:
            connection.close()
        except Exception:  # noqa: BLE001 - closing a broken connection changes nothing of the outcome
            pass
    if kind == "command":
        ctx.log(f"the command affected {affected} rows", rows=affected)
        return {"columns": names, "rows": [], "row_count": 0, "rows_affected": affected}
    rows = [{name: cell(value, name) for name, value in zip(names, row, strict=True)} for row in found]
    ctx.log(f"the query gave {len(rows)} rows", rows=len(rows))
    return {"columns": names, "rows": rows, "row_count": len(rows), "rows_affected": 0}


if __name__ == "__main__":
    main(handle)
