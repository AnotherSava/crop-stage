---
name: project_no_mac_clone
description: crop-stage has no clone on the Mac, so the after-push pull notice to it is refused with unknown_project
metadata:
  type: project
---

crop-stage is cloned only on the Windows desktop. On 2026-12-24 the Mac's projects folder had no clone of it. So after every push, the pull notice that `push.py` sends to `AIR/crop-stage` comes back `refused — unknown_project`. That is expected: it does not mean the folder was renamed, and there is no session to start there.

**How to apply:** read that refusal as expected and move on. If a Mac clone is ever made, the notice starts arriving with nothing renamed; delete this memory then.
