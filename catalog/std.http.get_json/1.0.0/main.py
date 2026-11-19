"""std.http.get_json: GET a JSON document and return one top-level field as text (the API scenario of M3)."""

import json
import sys
import urllib.error
import urllib.request
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent / "sdk"))

from automatrpa.step import PermanentError, StepContext, TransientError, main  # noqa: E402


def handle(ctx: StepContext) -> dict[str, object]:
    url = str(ctx.inputs["url"])
    if not url.startswith(("http://", "https://")):
        raise PermanentError("the url must start with http:// or https://")
    request = urllib.request.Request(url, headers={"Accept": "application/json"}, method="GET")
    try:
        with urllib.request.urlopen(request, timeout=int(ctx.inputs.get("timeout_ms", 10000)) / 1000) as response:
            status = response.status
            body = response.read(1024 * 1024 + 1)
    except urllib.error.HTTPError as error:
        if error.code >= 500 or error.code == 429:
            raise TransientError(f"the server answered {error.code}") from None
        raise PermanentError(f"the server answered {error.code}") from None
    except (urllib.error.URLError, TimeoutError, OSError) as error:
        raise TransientError(f"the server cannot be reached: {type(error).__name__}") from None
    if len(body) > 1024 * 1024:
        raise PermanentError("the answer is larger than 1 MiB")
    try:
        document = json.loads(body)
    except ValueError:
        raise PermanentError("the answer is not JSON") from None
    field = str(ctx.inputs["field"])
    if not isinstance(document, dict) or field not in document:
        raise PermanentError(f"the answer has no field {field!r}")
    ctx.log(f"GET answered {status}")
    value = document[field]
    return {"status": status, "value": value if isinstance(value, str) else json.dumps(value)}


if __name__ == "__main__":
    main(handle)
