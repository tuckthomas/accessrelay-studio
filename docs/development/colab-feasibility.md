# Consumer Colab on Windows · Stage 1

**26 December 2026 · Remote activation blocked.** The subscription check passed. The official CLI has no supported native Windows target. The service stays disconnected until a supported runner and a live test pass. No runtime was allocated, no data uploaded, and no purchase or Cloud billing setup attempted.

## Evidence

| Check | Result |
|---|---|
| Subscription | Confirmed in the signed-in Colab settings. The notebook's **Additional connection options → View resources** panel exposed the balance without connecting. Account-specific figures are in the private checklist. |
| Allowance | The panel reported no active sessions. A pooled balance cannot establish the source or expiration of every unit. Require a subscriber-confirmed included allowance and a smaller or equal explicit session ceiling. Block if required attribution cannot be established. |
| CLI | [Google's platform list](https://github.com/googlecolab/google-colab-cli#colab-cli) supports Linux and macOS. [Release 0.8.1](https://pypi.org/project/google-colab-cli/0.8.1/) is the test pin. A platform-independent wheel tag does not establish Windows support. |
| Installation | Created a disposable Windows environment with uv 0.12.0 and CPython 3.13.14. Installing `google-colab-cli==0.8.1` failed resolving pypi.org (11001). No installed or cached CLI was found. The default Python 3.11 is below the [declared minimum](https://github.com/googlecolab/google-colab-cli/blob/main/pyproject.toml). |
| Linux option | `wsl.exe -l -q` returned `Wsl/E_ACCESSDENIED` in the execution environment. This leaves installed distributions unknown. Test an available Linux environment on the same PC before committing to WSL as the bridge. No OS features were changed. |
| CLI and GPU proof | OAuth identity, usage, session listing, hardware, elapsed startup, cancellation, file round trip, kernel reuse, before/after usage and verified shutdown are untested. Browser sign-in only verified the subscription. |

## Workload decisions

The [terms](https://research.google.com/colaboratory/tos_v6.html) incorporate the [usage restrictions](https://research.google.com/colaboratory/faq.html). Each subscriber must control their own private session. No account sharing, paid API, hosted endpoint, proxy, tunnel, artificial keepalive, or unattended queue. A conditional decision below permits an interactive test with included units after the platform and authorization checks. It does not enable a production route.

| Workload | Decision | Boundary |
|---|---|---|
| Development text generation | Conditional | One explicit inference request at a time. Use private inputs, keep tools local, no hosted chat API. |
| Clip transcription | Conditional | User-selected, authorized file. No microphone feed. |
| Standard TTS | Conditional | Typed text and a non-imitative stock voice. No reference audio or embeddings. |
| Vision training | Conditional | Authorized, reviewed dataset and fixed recipe. Evaluate and promote locally. |
| Vision experiments | Conditional | Interactive, bounded experiments only. No distributed workers. |
| Cloning, reference TTS, voice training and conversion | Local only | Colab prohibits deepfake creation. Permission for this broader workflow remains unresolved. |
| Commands, live gameplay and Xbox audio | Local only | Keep control and audio paths independent of session availability. |
| Other or unreviewed recipes | Block | Require an explicit supported recipe and verification. |

## Repeatable qualification sequence

1. In an isolated Linux environment with Python 3.12 or newer, install the pinned release. Use a private, disposable user configuration. Run `colab version` and review the installed help. Stop on billing, project setup, additional subscriptions or payment requests. Do not use application-default credentials, `colab auth` (GCP), `pay`, SSH or Drive.
2. Use default user OAuth for `colab usage` and `colab sessions`. Verify the account locally. [Google documents](https://github.com/googlecolab/google-colab-cli/blob/main/docs/04_automation_and_utility.md) the diagnostic `whoami` as developer-only. Verify availability before use. Do not export identity, scopes or CLI history. Fail closed on unknown identity or output. Compare account-wide balance, rate and assignments with the resources panel.
3. Only after explicit permission for one included-unit test, record the chosen device, CU ceiling, reserve, timeout and before reading. Use a fresh random name and require it to be absent before allocation. Start one named session. Bind every operation to its verified identity. Do not retry with a different accelerator.
4. Time allocation through the first device check. Verify the actual device and fresh rate. Upload a synthetic file, read it and set a random marker in the kernel. In a second execution verify the marker, write a copy and compare the downloaded bytes. Interrupt a short synthetic waiting job. Reject delayed success. Stop early on any failing check.
5. In a cleanup handler stop only the owned session, even on cancellation. Confirm absence in the session list, check other sessions were preserved and record final usage. If uncertain, flag cleanup unconfirmed and prevent a new allocation. Usage deltas include all account activity.

## Fixtures for the session adapter

Run `python src/AccessRelayStudio/Verification/Colab/check_cli.py` from the Studio repository for the offline check. On an eligible isolated Linux or macOS runner, after user OAuth, add `--check-account` to verify the pinned CLI, compare the subscriber email locally, inspect aggregate usage and check session listing. This diagnostic only issues `whoami`, `usage` and `sessions`. It refuses native Windows, ends on unrecognized output and never starts a runtime. A successful diagnostic does not authorize GPU use.

[cli-fixtures.json](../../src/AccessRelayStudio/Verification/Colab/cli-fixtures.json) contains **synthetic** cases for offline tests. Usage fields follow Google's [documented format](https://github.com/googlecolab/google-colab-cli/blob/main/docs/04_automation_and_utility.md). Error messages, codes and values are illustrative. Never replay the command field. Replace assumptions with redacted observed output when qualifying the pin. An idle rate of zero is valid before allocation but cannot estimate the duration of a running job. Unknown readings must not be interpreted as zero cost.
