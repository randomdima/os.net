# common: what spans the layers

| Doc | What |
|---|---|
| [OS-Plan.md](OS-Plan.md) | Principles, target architecture, layers (§3.14), decisions record, phases, test strategy |
| [Status.md](Status.md) | What each milestone and phase delivered |
| [Tech-Debt.md](Tech-Debt.md) | The tech-debt register: its rules, where each ID is (each layer keeps its own), and the cross-layer items |
| [OS-Research.md](OS-Research.md) | Background research and measurements |
| [Build-And-Run.md](Build-And-Run.md) | How to build, boot, run the UI demo, use the device and define an image; every build command |
| [Engineering-Notes.md](Engineering-Notes.md) | Gotchas, debugging switches, measuring recipes, this machine's facts |
| [Restructure-Plan.md](Restructure-Plan.md) | The layer and slice layout, its rules and the move |
| [Hardware-Plan.md](Hardware-Plan.md) | The first real machine (a Ryzen 7 255 mini PC): booting, Ethernet and the admin page first, then the whole device |
| [Remote-Diagnostics-Plan.md](Remote-Diagnostics-Plan.md) | Driving a running os.net over the network: the admin service and page, live logs, the development machine's client, and reloading a new nucleus in place |

| Folder | What |
|---|---|
| `build/` | The host's programs outside .NET and their packages (`prerequisites.targets`), the fetches (`fetch.targets`), the build's tasks (C# files in `tasks/`, declared in `tasks.targets`), the images' targets (`image.targets`, imported by `OsNet.proj` after each layer's `layer.targets`), the test tiers (`tests.targets`); repository checks (`tools/tree-check.cs`: folder structure, layer references, Markdown links, the prerequisites' package lists) |
| `tools/` | The QEMU runner (`qemu/`, `OsNet.Qemu`: the machine, interactive and test runs, the symbolised stack, the network tests' echo server; the system test builds its machine from it), the profile report (`profile-report/`) |
| `tests/` | The system test (`system/`, `OsNet.SystemTest`): boots an image and drives its shells over serial |
| `images/` | The images' definitions (Build-Plan.md M17): one JSON file per image, its boot entries' kernel command lines and what it carries, checked against `image.schema.json` |
| `third_party/` | The Terminus console font (the nucleus's console and the host's text screen) |

Doc names are unique in the repository and stay stable when a doc moves, so code cites them by name and ID (`OS-Plan.md D64`, `Tech-Debt C28`).
