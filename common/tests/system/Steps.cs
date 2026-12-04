using System.Collections.Generic;
using System.IO;
using System.Text;
using OsNet.GpuHarness;
using static OsNet.SystemTest.Interaction;
using static OsNet.SystemTest.Screen;
using static OsNet.SystemTest.Web;

namespace OsNet.SystemTest
{
    /// <summary>
    /// A command sent at a prompt; substrings that must appear in its output ("!text": must not); the prompt that follows
    /// (the host shell's by default); a host action run once the output shows <paramref name="Marker"/>; host hooks before
    /// the command and after its prompt. Each hook returns its failures.
    /// </summary>
    internal sealed record Step(string Command, string[] Expected, byte[] Prompt = null, byte[] Marker = null, Hook Action = null,
                                Hook Before = null, Hook After = null)
    {
        public byte[] Awaits => Prompt ?? Machine.Prompt;
    }

    internal static class Steps
    {
        private static readonly byte[] P = Machine.Prompt;
        private static readonly byte[] R = Machine.RecoveryPrompt;

        private static byte[] B(string marker) => Encoding.ASCII.GetBytes(marker);

        /// <summary>
        /// The GPU harness's scenes (GPU-Plan.md V5): each shown still on a screen of the references' size, its swapchain
        /// image read back and its scanout captured, then rendered off screen; all three compared with the scene's reference.
        /// </summary>
        private static IEnumerable<Step> HarnessSteps()
        {
            string size = $"{Scenes.Width}x{Scenes.Height}";
            foreach ((string name, Scene scene) in Scenes.All)
            {
                string arguments = Scenes.Arguments(name);
                // The samples draw every frame and report what steady frames allocate; the viewer draws one frame and then idles.
                string[] steady = scene.Page != null ? [] : [" 0 B allocated over the "];
                yield return new($"run {scene.App} 3 {arguments} --dump /disk/harness/{name}.swapchain.ppm",
                                 [$"{size} on", "on the screen", "frame written to", .. steady, $"{scene.App} exited with 0"],
                                 Marker: B("on the screen"), Action: CaptureScanout(name), Before: EnsureMode(Scenes.Width, Scenes.Height),
                                 After: CompareScene(name, "swapchain", "scanout"));
                yield return new($"run {scene.App} 1 --offscreen {arguments} --size {size} --dump /disk/harness/{name}.offscreen.ppm",
                                 ["off screen", "frame written to", $"{scene.App} exited with 0"], After: CompareScene(name, "offscreen"));
            }
        }

        // virtio-gpu's default mode is 1280x800 (QEMU's xres/yres); SeaBIOS gives Limine's framebuffer (VGA) 1024x768.
        public static readonly Step[] Gpu =
        [
            new("devices", ["1af4:1050 class 03.00.00  virtio-gpu gpu0"]),
            new("gpu", ["display 0 asks for 1280x800", "edid: preferred 1280x800", "scanout 0: 1280x800", "mode changes, 0 errors", "errors 0,"]),
            new("echo screen", ["screen"], P, B("\nscreen"), CheckConsole(1280, 800)),
            new("gpu pattern 3", ["gpu: pattern on screen 1280x800", "gpu: pattern done"], P, B("gpu: pattern on screen"), CheckPattern),
            new("echo screen", ["screen"], P, B("\nscreen"), CheckConsole(1280, 800)),
            new("gpu cursor", ["gpu: cursor defined and moved 20 times; all consumed, 0 dropped"]),
            new("gpu cursor hide", ["gpu: cursor hidden"]),
            // Input-Plan.md I1, I2: the input port delivers to the app that holds the screen: a key and a click posted from the
            // shell (I1), then the virtio tablet, mouse and keyboard through QMP (I2; the tablet's middle is the screen's, 1280x800).
            new("start inputecho 30 --count 16", ["started inputecho"]),
            new("input send key 0x04 a", ["input: key 04 sent"], Before: WaitFor("inputecho: listening with the screen", since: "started inputecho")),
            new("input send click 10 20", ["input: click at 10,20 sent"]),
            new("input", ["events delivered", "cursor: arrow at 645,197, 1 images and 1 moves sent"], Before: InjectVirtioInput,
                After: ExpectLines(since: "started inputecho", until: "inputecho: 16 events, 0 dropped",
                    "inputecho: KeyDown code 04 key Character text a", "inputecho: KeyUp code 04", "inputecho: PointerMove 10,20",
                    "inputecho: ButtonDown Left at 10,20", "inputecho: ButtonUp Left at 10,20",
                    "inputecho: PointerMove 640,200", "inputecho: PointerMove 645,197", "inputecho: ButtonDown Left at 645,197",
                    "inputecho: ButtonUp Left at 645,197", "inputecho: Wheel 0,1 at 645,197", "inputecho: KeyDown code 04 key Character text a modifiers None",
                    "inputecho: KeyUp code 04 key Character modifiers None", "inputecho: KeyDown code e1 key Shift modifiers Shift",
                    "inputecho: KeyDown code 04 key Character text A modifiers Shift", "inputecho: KeyUp code e1 key Shift modifiers None")),
            // Input-Plan.md I5: the cursor follows the pointer (its position is the host's word: VNC never sends it), its image as
            // the display got it.
            new("echo cursor", ["cursor"], P, B("\ncursor"), CheckCursorVnc),
            // Input-Plan.md I4: the German layout through the virtio keyboard into the console (Y and Z swapped, Shift+2 a quote);
            // Caps Lock on the keyboard's LED (a status report the device takes), and off again.
            new("input layout de", ["input: layout de"]),
            new("keys:echo yz{shift-2}", ["\nzy\"\n"]),
            new("keys:echo a{caps_lock}", ["\na\n"]),
            new("input", ["layout de, locks CapsLock", "keyboard: QEMU Virtio Keyboard", "1 LED reports"]),
            new("keys:{caps_lock}echo b", ["\nb\n"]),
            new("input layout us", ["input: layout us"]),
            new("input", ["layout us, locks None", "2 LED reports"]),
            // The present path allocates nothing (GPU-Plan.md section 4.5a).
            new("gpu bench", ["gpu: bench: full-screen present", "over 100; 0 B allocated", "gpu: bench: one text row present", "over 200; 0 B allocated",
                              "gpu: bench: draw and present", "over 50; 0 B allocated"]),
            new("gpu wait-mode 20", ["gpu: mode 1152x720 after"], P, B("gpu: waiting for a mode change"), Vnc.Resize(1152, 720)),
            new("gpu", ["display 0 asks for 1152x720", "edid: preferred 1152x720", "scanout 0: 1152x720", "1 mode changes, 0 errors", "errors 0,"]),
            new("echo screen", ["screen"], P, B("\nscreen"), CheckConsole(1152, 720)),
            new("gpu", ["errors 0,"]),
            // Stopping the host resets the device, which hands the screen back to the VGA side and the nucleus's console.
            new("recovery", ["recovery shell"], R),
            new("echo screen", ["screen"], R, B("\nscreen"), CheckConsole(1024, 768)),
            new("init", ["starting OsNet.Host", "Shell ready", "os.net shell."]),
            new("gpu", ["scanout 0: 1152x720", "0 mode changes, 0 errors"]),
            new("echo screen", ["screen"], P, B("\nscreen"), CheckConsole(1152, 720)),
        ];

        // No VGA with virtio-gpu-gl: boot and the recovery shell are on serial only. The console's scanout is a GL texture, which
        // QEMU's screendump cannot read ("no surface"); its presents and errors are checked through `gpu` instead.
        public static readonly Step[] Venus =
        [
            new("devices", ["1af4:1050 class 03.80.00  virtio-gpu gpu0"]),
            new("gpu", ["display 0 asks for 1280x800", "scanout 0: 1280x800", "errors 0,", "3D: context-init yes, blobs yes, capsets", "venus",
                        "host-visible: {hostmem} MiB ({hostmem} MiB free) in BAR", "64-bit, prefetchable", "contexts 0, blobs 0"]),
            new("gpu caps", ["capset 4 venus: version", "venus: wire format", "blob id 0 yes"]),
            new("gpu venus", ["vkEnumerateInstanceVersion 1.", "(from the blob); reply blob", "(WriteBack)"]),
            new("gpu blob", ["(4096 KiB, WriteBack) written at 0x0, read back at 0x1000: all bytes match"]),
            // Submitting allocates nothing (GPU-Plan.md section 4.5a).
            new("gpu bench3d", ["gpu: bench: submit and fence, blocking: median", "over 500; 0 B allocated", "gpu: bench: submit and fence, awaitable polled",
                                "over 400; 0 B allocated", "gpu: bench: submit and fence, awaited: median", "gpu: bench: venus command and reply: median",
                                "over 300; 0 B allocated", "gpu: bench: blob map and unmap: median", "over 200; 0 B allocated"], Before: MeasureHostLoad),
            new("gpu", ["errors 0,", "contexts 0, blobs 0", "({hostmem} MiB free)"]),
            // Vulkan through an unmodified binding (GPU-Plan.md V3): the samples against the CPU and the Vulkan baselines, which
            // allocate nothing per iteration; the GPU's Mandelbrot zoom on a swapchain (since V5) with its first frame checked
            // against the CPU, and the 3D text with its first frame's "O" found.
            new("run vkcompute all", ["vkcompute: add 1048576 floats: matches the CPU", "vkcompute: reduce 1048576 uints", ": matches",
                                      "every pixel matches the CPU", "vkcompute: all samples match the CPU", "vkcompute exited with 0"]),
            new("run vkcompute bench 1000", ["vkcompute bench: vkQueueSubmit call (empty command buffer): median", "vkcompute bench: vkQueueSubmit + fence (empty command buffer): median",
                                             "vkcompute bench: record + submit + fence (one dispatch): median",
                                             "vkcompute bench: copy 64 MiB device-local to device-local:", "vkcompute bench: copy 16 MiB device-local to host-visible:",
                                             " 0 B allocated over ", "vkcompute exited with 0"], Before: MeasureHostLoad),
            // What a small buffer with memory of its own costs, and 4096 host-visible ones held at once, each a blob (Tech-Debt.md S39).
            new("run vkcompute memory 200", ["vkcompute memory: host-visible 4 KiB buffer: create+allocate+bind+map median",
                                             "vkcompute memory: device-local 4 KiB buffer: create+allocate+bind median",
                                             "buffers 1025-4096 held at once:", "vkcompute memory: 4096 freed in", "vkcompute exited with 0",
                                             "!held at once failed"], Before: MeasureHostLoad),
            new("run mandelbrot 3 --check", ["on the screen", "the first frame matches the CPU", " 0 B allocated over the ", "vulkan: swapchain 1280x800 (blob scanout)",
                                             " 0 errors", "mandelbrot exited with 0"]),
            // The samples on the screen report the GPU's time per frame from timestamp queries (GPU-Perf-Plan.md F0).
            new("run text3d 3 --check", ["on the screen", " 0 B allocated over the ", "the first frame shows the word where it belongs", "vulkan: swapchain 1280x800 (blob scanout)",
                                         ", gpu ", " 0 errors", "text3d exited with 0"], Before: MeasureHostLoad),
            // Graphics and presentation (GPU-Plan.md V4): a graphics pipeline with dynamic rendering, presented through a
            // VK_KHR_display swapchain whose images the scanout shows in place; its first frame read back and checked, nothing
            // allocated per frame; then the same off screen.
            new("run triangle 3 --check", ["on the screen", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                           "vulkan: swapchain 1280x800 (blob scanout)", " 0 errors", "triangle exited with 0"], P,
                B("on the screen, 3 images"), CheckTriangleOnScreen, Before: MeasureHostLoad),
            // Depth, indexed and instanced draws, and blending (V5).
            new("run cubes 3 --check", ["on the screen", "the first frame shows the cubes in depth under the band", " 0 B allocated over the ",
                                        "vulkan: swapchain 1280x800 (blob scanout)", ", gpu ", " 0 errors", "cubes exited with 0"], Before: MeasureHostLoad),
            // Show when ready (Tech-Debt.md S41): a frame drawn on change meets an idle swapchain and is shown as soon as it is
            // rendered; MAILBOX keeps the newest present, the app unpaced and the display at its rate.
            new("run triangle 3 --every 100 --check", ["a frame every 100 ms", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                                       "vulkan: swapchain 1280x800 (blob scanout): ", " 0 errors", "triangle exited with 0"], Before: MeasureHostLoad),
            new("run triangle 3 --mailbox --check", ["on the screen, 3 images, mailbox", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                                     "vulkan: swapchain 1280x800 (blob scanout, mailbox): ", " replaced, interval ", " 0 errors", "triangle exited with 0"],
                Before: MeasureHostLoad),
            // Presents that say what changed, shown in place (GPU-Perf-Plan.md F4): the flush covers the triangle's square.
            new("run triangle 3 --damage --check", ["on the screen, 3 images, damage", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                                    "vulkan: swapchain 1280x800 (blob scanout): ", " 0 errors", "triangle exited with 0"],
                P, B("on the screen, 3 images"), CheckTriangleOnScreen, Before: MeasureHostLoad),
            // Just in time (GPU-Perf-Plan.md F3): each frame waits until the one before it is shown (VK_KHR_present_wait), so it is
            // seen about a refresh after it is drawn, not two.
            new("run triangle 3 --paced --check", ["on the screen, 3 images, paced", "the first frame shows the triangle where it belongs", " 0 B allocated over the ",
                                                   "vulkan: swapchain 1280x800 (blob scanout): ", " 0 errors", "triangle exited with 0"], Before: MeasureHostLoad),
            // Samplers, sampled and storage images, an upload through vkCmdCopyBufferToImage (Tech-Debt.md S38).
            new("run textures 3 --check", ["on the screen", "the palette filtered, tiled and the pattern sampled where they belong", " 0 B allocated over the ",
                                           "vulkan: swapchain 1280x800 (blob scanout)", " 0 errors", "textures exited with 0"]),
            new("echo screen", ["screen"], P, B("\nscreen"), CheckConsoleVnc(1280, 800)),
            // Input-Plan.md I5: a click on the page, through the tablet, reported with the element under it (the first box: body's
            // margin 16 px, the box 200x40).
            new("run htmlview /disk/pages/01-boxes.html 3", ["on the screen", "htmlview: click Left at 100,30 on div.row.fixed", "htmlview exited with 0"],
                P, B("on the screen"), ClickAt(100, 30)),
            new("input", ["cursor: arrow at 100,30"]),
            // Interaction-Plan.md U3.1: hover and active styles follow the tablet, read back through VNC; the click goes to the button.
            new("run htmlview /disk/pages/08-states.html 5", ["on the screen", "htmlview: click Left at 40,62 on div#button.button", "htmlview: input to presented: median ",
                                                             "htmlview exited with 0"],
                P, B("first frame presented"), CheckStatesVnc),
            // Interaction-Plan.md U3.3: the wheel scrolls the list under the pointer, End the page, read back through VNC.
            new("run htmlview /disk/pages/09-scroll.html 5", ["on the screen", "htmlview exited with 0"], P, B("first frame presented"), CheckScrollVnc),
            // Interaction-Plan.md U3.4: a checkbox checked by a click, a radio button through its label.
            new("run htmlview /disk/pages/10-forms.html 5", ["on the screen", "htmlview: change on input#terms.tick: checked",
                                                            "htmlview: change on input#large.dot: checked", "htmlview exited with 0"],
                P, B("first frame presented"), CheckFormsVnc),
            // Interaction-Plan.md U3.5: typing into a field with the keyboard, committed by Tab.
            new("run htmlview /disk/pages/10-forms.html 4", ["on the screen", "htmlview: change on input#name.field: value 'Jane Doe Jr'", "htmlview exited with 0"],
                P, B("first frame presented"), TypeIntoField),
            // Interaction-Plan.md U3.6: continuous motion (spinning, pulsing, colour-cycling) at the display's rate through blob
            // scanout. The engine allocates nothing per frame (AnimationTests); the viewer's two input-port calls a frame allocate
            // through the app proxies' App.Current switch (Tech-Debt.md S49), so the step only shows the figure.
            // The display's rate is its EDID's (GPU-Perf-Plan.md F2: about 75 Hz under egl-headless), which the FIFO baselines judge.
            new("run htmlview /disk/pages/motion.html 4", ["on the screen", " frames in 4.", " B allocated per frame after the first second",
                                                          "vulkan: swapchain 1280x800 (blob scanout): ", "frames shown, interval 1", " 0 errors",
                                                          "htmlview: frame on the app thread (update to presented): median ", "htmlview exited with 0"],
                Before: MeasureHostLoad),
            // The UI engine's GPU time per frame, from its timestamps around each frame's commands (GPU-Perf-Plan.md F0).
            new("run htmlview /disk/pages/08-states.html 1 --offscreen --frames 120", ["off screen over 120 frames", "GPU per frame: median ", "htmlview exited with 0"],
                Before: MeasureHostLoad),
            // Components-Plan.md U4.1: a C# app on the UI host, driven by keyboard: its handlers switch the theme, resize, save.
            new("run settings 5", ["on the screen", "settings: theme dark", "settings: saved Ann, 18 px, dark, notifications on", "settings exited with 0"],
                P, B("first frame presented"), DriveSettings()),
            // Components-Plan.md U4.2: a list made in code: added to, filtered as typed, an item removed.
            new("run tasklist 8", ["on the screen", "tasklist: added buy milk; shown 5 of 5", "tasklist: filter 'bu'; shown 2 of 5: Buy bread, buy milk",
                                   "tasklist: removed Buy bread; shown 1 of 4: buy milk", "tasklist exited with 0"], P, B("first frame presented"), DriveTasks),
            // Desktop-Plan.md DT1: the desktop as it boots, one home tab beside the sidebar; tabs opened, switched and closed and
            // the sidebar collapsed and expanded by keys, an app started from home, its widgets ticking; then a Vulkan sample
            // takes the screen and gives it back (System-UI-Plan.md U5.3).
            new("run desktop 40", ["desktop: ", " apps installed, ", " with a manifest", "desktop: clock: ", "desktop: tab 1 opened (home), theme dark",
                                   "on the screen", "desktop: widgets: ", "desktop: tab 2 opened (home), 2 tabs", "desktop: tab 1 shown (1 of 2: New tab)",
                                   "desktop: tab 2 shown (2 of 2: New tab)", "desktop: started hello as ", " in tab 2", "desktop: hello (", ") ended with 0",
                                   "desktop: tab 2 closed, tab 1 shown, 1 tabs", "desktop: sidebar collapsed", "desktop: sidebar expanded",
                                   "desktop: started triangle as ", "screen: handed from desktop (", "screen: back to desktop (", "screen: desktop (",
                                   ") loses the screen", "desktop exited with "],
                P, B("first frame presented"), DriveDesktop),
            // Desktop-Plan.md DT3: apps as views, each guest in a load context of its own inside the desktop's app. Calculator opened
            // from home and used by clicks and keys, its display read through VNC, its tab closed and its context unloaded; a
            // view that throws in its startup replaced by its notice, the desktop untouched, its context unloaded too.
            new("run desktop 60", ["desktop: tab 1 opened (home)", "desktop: view calculator opened in tab 1", "calculator: a view at ",
                                   "os.net: unloaded view calculator (", "desktop: view faultyview opened in tab ",
                                   "view faultyview: its app failed: System.InvalidOperationException: faultyview throws in its startup, on purpose",
                                   "desktop: view faultyview in tab ", "os.net: unloaded view faultyview (", "desktop exited with "],
                P, B("first frame presented"), DriveCalculatorView),
            // Desktop-Plan.md DT4: two Shell tabs, each a guest and a session of its own; UI demo as a view, its tabs switched; the
            // guests unloaded as the desktop ends.
            new("run desktop 90", ["desktop: tab 1 opened (home)", "desktop: view shell opened in tab ", "shell: [prompt] run hello",
                                   "shell: Hello from IL on os.net!", "desktop: view shell-2 opened in tab ", "shell-2: [prompt] echo second",
                                   "shell-2: second", "desktop: view uidemo opened in tab ", "uidemo: tab Form", "desktop exited with "],
                P, B("first frame presented"), DriveShellAndDemoViews),
            // Components-Plan.md U4.4: the settings panel as a Razor component, by the same keys and to the same pixels.
            new("run razorsettings 6", ["razorsettings: first render ", "on the screen", "razorsettings: theme dark",
                                        "razorsettings: saved Ann, 18 px, dark, notifications on", "razorsettings exited with 0"],
                P, B("first frame presented"), DriveSettings("razorsettings")),
            // Blazor Native's apps/UiDemo: a tab panel of examples, walked by keys: every tab, a switch, a toast seen on the screen, a dialog.
            // On the hosting model since its HM8, its host page and sheets from /disk/apps/wwwroot; the engine's own lines say
            // "app:" on os.net, which gives no entry assembly (Tech-Debt E43).
            new("run uidemo 10", ["app: page and first render ", "on the screen", "uidemo: tab Form", "uidemo: tab Data", "uidemo: tab Widgets",
                                  "uidemo: tab Events", "uidemo: tab Scrolling", "uidemo: tab Dashboard", "uidemo: Wi-Fi off", "uidemo: toast 1", "uidemo: dialog cancelled",
                                  "uidemo exited with 0"], P, B("first frame presented"), DriveUiDemo),
            // Components-Plan.md U4.3: the same list as a Razor component in the engine's DOM, by the same keys.
            new("run razortasks 8", ["razortasks: first render ", "on the screen", "razortasks: added buy milk; shown 5 of 5",
                                     "razortasks: filter 'bu'; shown 2 of 5: Buy bread, buy milk", "razortasks: removed Buy bread; shown 1 of 4: buy milk",
                                     "razortasks: last event ", "razortasks exited with 0"], P, B("first frame presented"), DriveTasks),
            // Interaction-Plan.md U3.2: links followed from the keyboard (Tab, Enter) and the tablet, and back through the history.
            new("run htmlview /disk/pages/08-states.html 8", ["on the screen", "htmlview: loaded /disk/pages/01-boxes.html in ",
                                                             "htmlview: loaded /disk/pages/08-states.html in ", "htmlview: click Left at 60,188 on a#link",
                                                             "htmlview exited with 0"],
                P, B("first frame presented"), NavigateByKeysAndClick),
            new("run triangle 1 --check --offscreen", ["off screen", "the first frame shows the triangle where it belongs", "triangle exited with 0"]),
            // The V3 way, for comparison: the swapchain copies each frame into the screen's 2D resource and presents it.
            new("gpu present copy", ["copy their images"]),
            new("run triangle 3 --check", ["on the screen", "the first frame shows the triangle where it belongs", "vulkan: swapchain 1280x800 (copy)", " 0 errors",
                                           "triangle exited with 0"], Before: MeasureHostLoad),
            // Presents that say what changed (GPU-Perf-Plan.md F4): the copy takes only the triangle's square, and the screen read
            // through VNC is still the triangle's.
            new("run triangle 3 --damage --check", ["on the screen, 3 images, damage", "the first frame shows the triangle where it belongs",
                                                    "vulkan: swapchain 1280x800 (copy)", "% of the image)", " 0 errors", "triangle exited with 0"],
                P, B("on the screen, 3 images"), CheckTriangleOnScreen, Before: MeasureHostLoad),
            new("gpu present blob", ["scan their images out in place"]),
            // A resized window while the triangle runs: the swapchain becomes suboptimal and the app makes one of the new size.
            new("start triangle 0", ["started triangle"]),
            new("gpu wait-mode 20", ["gpu: mode 1152x720 after"], P, B("gpu: waiting for a mode change"), Vnc.Resize(1152, 720)),
            new("stop triangle", ["stopped with 0", "vulkan: swapchain 1152x720 (blob scanout)"]),
            new("echo screen", ["screen"], P, B("\nscreen"), CheckConsoleVnc(1152, 720)),
            new("gpu wait-mode 20", ["gpu: mode 1280x800 after"], P, B("gpu: waiting for a mode change"), Vnc.Resize(1280, 800)),
            // The harness (GPU-Plan.md V5): every scene against its reference image.
            .. HarnessSteps(),
            new("gpu", ["errors 0,", "contexts 0, blobs 0", "({hostmem} MiB free)", "vulkan on venus: instances 0, objects 0"]),
            // A host stopped with contexts and blobs live: the device reset releases them, and the restarted host's driver starts clean.
            new("recovery", ["recovery shell"], R),
            new("init", ["starting OsNet.Host", "Shell ready", "os.net shell."]),
            new("gpu", ["errors 0,", "contexts 0, blobs 0", "submissions 0"]),
            new("gpu venus", ["vkEnumerateInstanceVersion 1."]),
        ];

        /// <summary>--bench --builtin-client: the built-in .NET HTTP client.</summary>
        public static readonly Step[] Bench =
        [
            new("run net bench", ["net exited with 0"]),
            new("gc reset", ["gc: "]),
            new("run web", ["web exited with 0"], P, B("web: listening on port"), m => WebBench(m)),
            new("gc", ["gc: "]),
        ];

        /// <summary>
        /// --bench: 3-system/io/network/tools/HttpLoad against 4-apps/web/Web in the
        /// background, so the shell can read the nucleus's CPU counters around each load (Runtime-Perf-Plan.md R35).
        /// </summary>
        public static readonly Step[] HttpLoadBench =
        [
            new("run net bench", ["net exited with 0"]),
            new("gc reset", ["gc: "]),
            new("start web", ["started web"]),
            new("cpu", [], Before: WebLoadBench),
            new("stop web", ["stopped with"]),
            new("gc", ["gc: "]),
        ];

        /// <summary>
        /// --bench --profile: the nucleus's sampling profiler over 4-apps/web/Web's steady state only (Runtime-Perf-Plan.md
        /// S0): the app runs in the background, warmed up before the window opens; the window closes before it stops.
        /// </summary>
        public static readonly Step[] ProfileBench =
        [
            new("gc reset", ["gc: "]),
            new("start web", ["started web"]),
            new("profile start", ["profiling"], Before: m => WebWarm(m)),
            new("profile report", ["profile written"], Before: WebProfileLoad),
            new("gc", ["gc: "], Before: WebQuit),
        ];

        public static readonly Step[] IsolationBench =
        [
            new("start greetserver", ["started greetserver"]),          // exported while hello runs below
            new("run hello", ["hello exited with 0"]),
            new("run hello", ["hello exited with 0"]),
            new("run -i hello", ["hello exited with 0"]),
            new("run -i hello", ["hello exited with 0"]),
            new("run -i hello", ["hello exited with 0"]),
            new("run greetclient bench 10000", ["us per call (forwarding proxy)"]),
            new("run greetclient bench 10000", ["us per call (forwarding proxy)"]),
            new("run -i greetclient bench 10000", ["us per call (copying proxy)"]),
            new("run -i greetclient bench 10000", ["us per call (copying proxy)"]),
            new("stop greetserver", ["stopped with"]),
            new("gc", ["gc: "]),
        ];

        public static readonly Step[] System =
        [
            new("help", ["apps", "recovery", "poweroff"]),
            new("echo system test 123", ["system test 123"]),
            new("config Shell", ["Shell:MaxFailures = 2"]),
            new("uptime", ["up ", " s"]),
            new("devices", ["1af4:1042 class 01.00.00  virtio-blk disk0", "1af4:1041 class 02.00.00  virtio-net net0", "1af4:1052 class 09"]),
            // Input-Plan.md I0: QMP reaches each virtio-input device; nothing in the guest reads them yet.
            new("echo input", ["input"], Before: InjectInputProbe),
            new("keys:echo typed on ps2 42", ["typed on ps2 42"]),
            // Input-Plan.md I3: the PS/2 keyboard through the host's input service into the line editor, with its editing keys.
            new("keys:echo 13{left}2{end}4", ["1234"]),
            new("keys:echo 1x23{left}{left}{left}{delete}", ["123\n"]),
            // Caps Lock on the PS/2 keyboard's LEDs (Set LEDs, which the keyboard acknowledges), and off again.
            new("keys:echo a{caps_lock}", ["\na\n"]),
            new("input", ["locks CapsLock", "ps2 keyboard: 1 LED reports"]),
            new("keys:{caps_lock}echo b", ["\nb\n"]),
            new("input", ["locks None", "ps2 keyboard: 2 LED reports"]),
            new("apps", ["hello", "fault", "diskhello", "web", "csc", "!Microsoft.", "!OsNet.", "!missinglib"]),
            new("run smoke", ["smoke exited with 0"]),
            new("run objects", ["objects exited with 0"]),
            new("run hello", ["Hello from IL on os.net!", "42", "hello exited with 0"]),
            new("run threads", ["threads exited with 0"]),
            new("run tasks", ["tasks exited with 0"]),
            new("jitcache", ["jitcache: on; linked", "boot (shared): "]),
            new("net", ["address 10.0.2.15 mask 255.255.255.0 gateway 10.0.2.2"]),
            new("ping 10.0.2.2", ["reply from 10.0.2.2: seq 1", "reply from 10.0.2.2: seq 3"]),
            new("ping 127.0.0.1", ["reply from 127.0.0.1: seq 1"]),
            new("host localhost", ["localhost has address 127.0.0.1"]),
            new("run httpd", ["GET /status", "GET /quit", "httpd: served 3 requests", "httpd exited with 0"], P, B("listening on port"), QueryHttpd),
            new("run web", ["web: stopped after 3 requests", "web exited with 0"], P, B("web: listening on port"), QueryWeb),
            new("run generichost", ["generichost: started in", "Hello, os.net (3 of 3)", "Stopping after 3 greetings",
                                    "generichost: stopped", "generichost: 3 greetings", "generichost exited with 0"]),
            new("run fault", ["Unhandled exception: System.InvalidOperationException: deliberate failure",
                              "at OsNet.Apps.Fault.Program.Fail(System.Int32)", "fault exited with 255"]),
            new("run fault thread", ["Unhandled exception on thread", "(doomed) of app fault: System.InvalidOperationException: deliberate failure",
                                     "fault: main thread continues after its thread failed", "fault exited with 255"]),
            new("run fault pool", ["Unhandled exception on thread", "of app fault: System.InvalidOperationException", "fault exited with 255"]),
            new("run -i hello", ["Hello from IL on os.net!", "42", "hello exited with 0"]),
            new("run -i fault thread", ["of app fault: System.InvalidOperationException: deliberate failure", "fault exited with 255"]),
            new("start leaky", ["started leaky as"]),
            new("ps", ["NAME", "leaky", "Running"]),
            new("stop leaky", ["leaky (", ") stopped with"]),
            new("ps", ["NAME", "!Running"]),
            new("run nosuchapp", ["no app named 'nosuchapp'"]),
            new("time", [" UTC"]),
            new("ls /disk", ["docs/", "readme.txt", $"{new FileInfo(Path.Combine(Paths.Root, "4-apps/dev/disk/readme.txt")).Length} B"]),
            new("cat /disk/readme.txt", ["os.net data disk", "Read through virtio-blk and FAT32."]),
            new("cat /disk/missing.txt", ["cat: "]),
            new("run primes", ["on {smp} CPUs", "parallel:", "primes exited with 0"]),
            new("run diskhello", ["Hello from diskhello, loaded from the disk!", "diskhello: a greeter says found by name, diskhello", "diskhello exited with 7"]),
            // Again, once the first run's context is gone: by name it gets this run's type, not the first's (freed) one.
            new("run diskhello", ["Hello from diskhello, loaded from the disk!", "diskhello: a greeter says found by name, diskhello", "diskhello exited with 7"]),
            new("run diskbench", ["diskbench: 4096 KiB in 4 KiB reads", "diskbench: 4096 KiB in 1024 KiB reads", "diskbench exited with 0"]),
            new("nonsense", ["unknown command: nonsense"]),
            new("exit", ["os.net shell. Type 'help' for commands."]),
            new("crash", ["The shell failed; restarting it", "shell crash requested", "os.net shell. Type 'help' for commands."]),
            new("crash", ["The shell failed 2 times within 60 s", "OsNet.Host exited with 1; recovery shell", "os.net recovery shell"], R),
            new("help", ["poweroff", "threads", "init"], R),
            new("echo system test 123", ["system test 123"], R),
            new("mem", ["KiB free of", "collections"], R),
            new("gc", ["freed", "live"], R),
            new("threads", ["threads,", "context switches"], R),
            new("uptime", ["up ", " s"], R),
            new("pci", ["8086:29c0", "1af4:1042", "1af4:1041"], R),
            new("run hello", ["Hello from IL on os.net!", "hello exited with 0"], R),
            new("nonsense", ["unknown command: nonsense"], R),
            new("init", ["starting OsNet.Host", "Shell ready", "os.net shell."]),
            new("echo back in the host", ["back in the host"]),
            new("ping 10.0.2.2", ["reply from 10.0.2.2: seq 1"]),
        ];
    }
}
