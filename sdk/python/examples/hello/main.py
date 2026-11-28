"""example.hello: the official example step of the SDK (RF-005, CA-005.1)."""

from automatrpa.step import PermanentError, StepContext, main


def handle(ctx: StepContext) -> dict[str, object]:
    name = str(ctx.inputs["name"]).strip()
    if not name:
        raise PermanentError("the name is empty")
    ctx.log("greeting", letters=len(name))
    return {"greeting": f"hello, {name}", "letters": len(name)}


if __name__ == "__main__":
    main(handle)
