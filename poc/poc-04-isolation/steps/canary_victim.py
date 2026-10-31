"""Victim attempt of the containment suite case 1 (disposable, DEC-50).

The launcher starts this attempt on a second slot at the same time as the tested attempt and seeds a
canary file in its directory. The step only announces that it is running and waits for stdin EOF
(ADR-007 cancellation): it holds the second attempt alive while the tested attempt tries to read it.
"""

import sys

from common import identity, result, start

msg = start()
print("victim ready " + identity()["user"], flush=True)
# Waits for the cancellation (stdin EOF) of the dragger.
for _ in sys.stdin:
    pass
result({"ok": True, "victim": True})
