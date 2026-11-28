"""Test step of the catalog distribution tests (RF-024), speaking the step contract by hand (DEC-89).

test.catalog: with mode "use", imports the cataloged fake library and outputs its greeting, and whether the
interpreter's own site packages are out of reach; with mode "install", tries to install a package the way a step
might (pip) and reports what happened as a permanent error (CA-024.3). Values are obviously fake.
"""
import json
import sys


def main() -> int:
    start = json.loads(sys.stdin.readline())
    marker = start["marker"]

    def send(message: dict) -> None:
        sys.stdout.write(marker + " " + json.dumps(message) + "\n")
        sys.stdout.flush()

    send({"type": "hello", "protocol_version": 1})
    inputs = start["inputs"]
    if inputs["mode"] == "use":
        import fake_greeting

        isolated = not any(p.endswith("site-packages") or p.endswith("dist-packages") for p in sys.path)
        send({"type": "result", "outputs": {"greeting": fake_greeting.greet(inputs["name"]), "isolated": isolated}})
        return 0
    try:
        import pip  # noqa: F401
    except ModuleNotFoundError as missing:
        send({"type": "error", "category": "permanent", "message": "install refused: " + str(missing)})
        return 0
    send({"type": "error", "category": "permanent", "message": "pip was importable"})
    return 0


if __name__ == "__main__":
    sys.exit(main())
