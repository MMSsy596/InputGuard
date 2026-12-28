# Windows manual acceptance checklist

Run on a disposable Windows VM or secondary PC with a snapshot, a working Windows login and no sensitive data. Keep remote control and startup locking off until recovery is verified. Record OS build, architecture, commit SHA and pass/fail/blocked for each case. Never mark a hardware test passed based on unit tests alone.

| Area | Acceptance case |
| --- | --- |
| Startup | Clean profile starts, settings can be reopened, and normal exit works. |
| Productivity | Calculator, timer, clipboard opt-out, screenshot and local OCR behave as described. |
| Recovery | On a test machine, verify configured unlock shortcuts, recovery dialog and normal Windows secure attention sequence. |
| Failure | Restart the app, test malformed settings, and confirm ordinary input and recovery after unexpected exit. |
| Accessibility | Keyboard navigation, scaling at 100/150/200%, high contrast and screen reader labels. |
| Privacy | Confirm disabled clipboard/notification/remote features do not collect or expose test data; clear stored test history. |
| LAN | Leave off unless explicitly testing with authorized devices; check unauthorized requests are rejected and sessions can be revoked. |
| Performance | Measure idle and active CPU/RAM on a named machine; report duration, tools, OS and sample ranges instead of absolute claims. |
| Packaging | Build Release on a clean Windows runner; record SHA and dependency versions. Do not distribute before recovery, privacy and security review. |

## Release gate

- [ ] CI build and tests pass on the exact commit.
- [ ] All relevant recovery and privacy checks pass on a real Windows system.
- [ ] Threat model and network exposure reviewed.
- [ ] Known issues and measured performance documented.
- [ ] Distribution rights and signing decision confirmed by the owner.

Pending items are not evidence of a passed release. Do not use test credentials or personal data in public logs.
