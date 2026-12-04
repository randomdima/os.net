# os.net — build and run

How to build os.net, boot it, run the UI demo and put it on the device. The build's design: [Build-Plan.md](Build-Plan.md); the test tiers: [OS-Plan.md](OS-Plan.md) §7; gotchas and the device's routines: [Engineering-Notes.md](Engineering-Notes.md).

## 1. Prerequisites

The README's [prerequisites](../README.md#prerequisites): the .NET SDK, the Fedora packages, Blazor Native's packages (`make -C ../blazor-native pack`), and for the UI in QEMU, KVM, a host GPU and QEMU's display modules.

## 2. Build and boot

```
dotnet build                                   # everything: the kernel, the apps, the data disk, the run and test images
dotnet run --project common/tools/qemu         # boot the run image; its shell on this terminal (help, apps, poweroff)
```

The build ends by listing each image it built, where it is (`build/osnet-NAME.iso`, and `build/reload/NAME/` for a reload image) and the command that runs it. The repository's `Directory.Build.rsp` turns the SDK's terminal logger off, since that logger hides the list; `-tl:on` brings it back. The first build fetches the pinned sources and boots the image once, headless, to compile the boot set's code cache (about a minute). `-- --uefi`, `-- --smp=8`, `-- --gpu=2d` and the rest: `dotnet run --project common/tools/qemu -- --help`.

## 3. The UI demo

```
dotnet run --project common/tools/qemu -- --image=uidemo
```

builds the `uidemo` image and boots it under Venus: Blazor Native's demo on QEMU's window, the shell on the terminal. Ctrl+Alt+Backspace gives the screen back to the console; `start uidemo` (or `start desktop`, the system UI) in the shell takes it again.

On the device, with its admin service reachable (`export OSNET_DEVICE=ADDRESS`):

```
build/host/OsNet.Remote/Release/net11.0/osnet-remote reload --image=uidemo-device
```

builds `uidemo-device`, sends it and reloads the device with it, confirmed. The GPU's engines start again after a reload when the boot before stopped them with the unload, which every build since GPU-Device-Plan.md R13a's device run does by itself; the stick written for R13 is older and needs `osnet-remote exec "stop uidemo" "gpu amd stop --unload"` before the reload. `uidemo` starts at boot beside the driver and its Vulkan instance waits for the driver's backend (GPU-Device-Plan.md R13b). The stick written for R13 (2026-12-03) starts the GPU and `uidemo` in its own default entry, so the demo is what the device boots into; without that stop first, a reload's start is refused and `uidemo-device` gets no GPU (`uidemo` ends with `missing: a Vulkan device`).

## 4. Images

Every image is a JSON file in [`common/images`](images/image.schema.json) (Build-Plan.md M17): its boot entries' kernel command lines, what it carries and the machine it is meant for. `dotnet build -p:Image=NAME` builds `build/osnet-NAME.iso`, and `build/reload/NAME` when it is a reload image; `osnet-qemu --image=NAME` and `osnet-remote reload|test|ensure --image=NAME` build it, then boot or reload it (`--no-build` skips the build).

| Image | What |
|---|---|
| `run` | The shell and the admin service; what `dotnet run --project common/tools/qemu` boots, and what the device reloads into by default |
| `uidemo` | `run` starting Blazor Native's UI demo, under Venus |
| `uidemo-device` | The device's image starting the AMD driver and the UI demo; a reload image only |
| `desktop`, `desktop-mirror` | `run` starting the desktop (Desktop-Plan.md), under Venus at 100 %; `desktop-mirror` with `remote.mode=mirror`, served at `http://127.0.0.1:8082/` |
| `desktop-device` | The device's image starting the AMD driver and the desktop at 200 % in mirror mode, served at `http://DEVICE:8082/`; a reload image only |
| `device` | The device's USB stick: a menu of the host, the kernel suites and the reboot test, the data disk inside, the GPU's firmware |
| `test`, `system` | The tiers' images: the kernel suites, the system test's boot |
| `device-gpu` | The device image starting the AMD driver's queues at boot, for the device tier's GPU part; a reload image only |
| `device-suites`, `device-reboot`, `reload` | The device-like and reload tiers' copies |

The ISOs boot under BIOS and UEFI alike: firmware and GPU are the machine's (`osnet-qemu`'s options, or a definition's `machine`), not the image's.

## 5. An image of your own

A file in `common/images` (or anywhere, given by its path: `-p:Image=.tmp/mine.json`, `--image=.tmp/mine.json`):

```json
{
  "$schema": "./image.schema.json",
  "extends": "run",
  "description": "The system UI at boot, under Venus.",
  "config": { "Apps": { "Start": ["admin", "desktop"] } },
  "machine": { "gpu": "venus" }
}
```

`config` is the kernel command line as structure: each key is a name the nucleus or the host reads (the host reads the command line as its configuration: `Apps.Start` is `Apps:Start`), nested objects join with `.`, `true` is a bare word, a list joins with `,`, and `null` removes an inherited name. `extends` merges another image under this one. Editors check a file against [`image.schema.json`](images/image.schema.json); the build checks the same and names the file and key it refuses. A definition also gives the system settings their defaults under the same names (`display.scale`, `input.layout`, `desktop.theme`, `desktop.accent`, `remote.mode`, …; `ISettingsStore`, Desktop-Plan.md DT6); what a person changes at run time is kept on `/disk` (`/disk/config/settings.conf`, read at boot once `/disk` is mounted) and wins over the definition's default until it is reset (`settings reset KEY` in the shell). The desktop takes its theme from its `--Theme=` argument until it follows `desktop.theme`. `desktop` boots into the desktop (`dotnet run --project common/tools/qemu -- --image=desktop`); `desktop-mirror` does too with `remote.mode=mirror`, and a browser on the development machine shows and drives it at `http://127.0.0.1:8082/` (the runner forwards `$OSNET_MIRROR_PORT`, 8082, to the guest's 8082).

For one build, `-p:Cmdline="WORD …"` sets command-line words on every image (each replacing its name's value, or added): `dotnet build -p:Cmdline=jitcache=off && dotnet run --project common/tools/qemu`. MSBuild splits `-p:` values at commas and semicolons: write them `%2C` and `%3B`.

## 6. The device

- **The stick:** `dotnet build -p:Image=device`, then `build/osnet-device.iso` written to a USB stick as it is (a hybrid image; Hardware-Plan.md H1).
- **A build on the device, no stick:** `osnet-remote ensure --image=device` (this build, over its `/disk`, confirmed), `osnet-remote reload --image=NAME [-- WORD…]`, `osnet-remote test` (the kernel suites). Agents share one device: Engineering-Notes.md, "The device loop" and "osnet-remote".
- **The device tier:** `dotnet build -t:DeviceTest -p:Device=ADDRESS` (or `$OSNET_DEVICE`): the kernel suites' loop, then the GPU part (GPU-Device-Plan.md R13b); `-p:DevicePart=gpu` runs the GPU part alone. Without a device it runs against the device-like machine, where the GPU part is skipped.
- **The device-like machine in QEMU:** `dotnet run --project common/tools/qemu -- --image=device`.

## 7. Tests

`dotnet build -t:Unit`, `-t:Kernel` (`-p:Tests=PREFIX` filters), `-t:CheckFast`, `-t:Check` (the full gate) and the other tiers: [OS-Plan.md](OS-Plan.md) §7. Each tier builds and boots its own image by name (`test`, `system`, `device`, …).

## 8. Other commands

| Command | Effect |
|---|---|
| `build/host/OsNet.Remote/Release/net11.0/osnet-remote status` | Drive a running os.net through its admin service (port 8081; QEMU forwards it to 127.0.0.1:8081): `status`, `log --follow`, `exec "CMD"`, `put`/`get`, `run APP.dll` (an app built here, run with no reboot), `screen`, `key`/`type`/`click`; `--device=HOST` for the device. Engineering-Notes.md, "osnet-remote" |
| `dotnet run --project common/tools/qemu -- --gpu=venus` | Boot with virtio-gpu-gl and Venus in a GTK window (`--hostmem=SIZE`, `--size=WxH`, `--headless`); no VGA, so boot shows on serial until the host draws. Needs KVM and a host GPU |
| `dotnet run --project common/tools/qemu -- --gdb` | Boot paused, with the GDB stub on `:1234` (`gdb build/kernel/osnet-kernel.elf -ex 'target remote :1234'`) |
| `dotnet build -p:Cmdline=crash && dotnet run --project common/tools/qemu` | A deliberate page fault, to show the panic path |
| `dotnet build -t:Kernel -p:Profile=1` | Also samples every CPU at each timer tick and reports at the end; `common/tools/profile-report/profile-report.cs build/serial-bios.log build/kernel/osnet-kernel.elf` sums the samples per function |
| `dotnet build -t:Kernel -p:Tests=bench -p:Smp=4` | The scheduling benchmarks (`bench.*`), which the plain suites skip |
| `dotnet build -t:GpuReference` | Renders the GPU harness's reference images with the sample apps on stock .NET (`-p:Scenes=cubes` for some); look at them before committing |
| `dotnet build -t:GpuBaseline` | Makes the last Venus run's measurements the baseline; refuses a busy host's unless `-p:Force=1` |
| `dotnet build -t:VenusProtocol` | Regenerates the Vulkan types and Venus encoder (needs `python3`); `HostTest` fails when they are stale |
| `dotnet build -t:VenusVectors -p:VenusProtocolSrc=DIR` | Regenerates the encoder tests' reference streams from a venus-protocol checkout |
| `dotnet build -t:AmdDefinitions` | Regenerates the AMD driver's registers and packets from the pinned Linux and Mesa files |
| `dotnet build -t:Regen` | Regenerates the sources fed by the pinned dotnet/runtime; run it after `OsNetRuntimeVersion` moves |
| `3-system/graphics/tools/venus-guest/venus-guest.cs` | The Venus reference: a Fedora guest with QEMU's Venus device prints `vulkaninfo --summary` |
| `dotnet clean` | Deletes the projects' outputs, the images and the logs; the fetched sources and native libraries stay (delete `build/` for everything) |

KVM is used when `/dev/kvm` is accessible; otherwise QEMU falls back to TCG.
