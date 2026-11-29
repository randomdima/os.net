using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using OsNet.Ui.App;
using OsNet.Ui.Platform.Android;

namespace OsNet.AndroidHost;

/// <summary>
/// The APK's one screen: the packed app full screen in a <see cref="UiSurfaceView"/>, its entry point on a thread of its
/// own. The app stops when its surface goes (the APK leaves the screen) and starts again on return (Tech-Debt W22); one that
/// fails shows its last console lines.
/// </summary>
[Activity(Name = "net.osnet.android.MainActivity", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTask,
    Theme = "@android:style/Theme.Material.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation | ConfigChanges.UiMode)]
public sealed class MainActivity : Activity
{
    /// <summary>The app thread's stack: a desktop main thread's, as the engine's recursive layout expects.</summary>
    private const int AppStack = 8 << 20;

    /// <summary>How often the app prints its metrics (UiMetrics): testers share them with the log.</summary>
    private const int MetricsSeconds = 10;

    private static ConsoleLog s_log;

    private FrameLayout _root;
    private Thread _thread;
    private bool _visible, _failed;

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (s_log == null)
        {
            s_log = ConsoleLog.Install();                       // before anything prints: a field initialiser would run only at its first use
            System.Environment.SetEnvironmentVariable("OSNET_UI_METRICS", MetricsSeconds.ToString());
            Display display = OperatingSystem.IsAndroidVersionAtLeast(30) ? Display : WindowManager?.DefaultDisplay;
            Console.WriteLine($"{PackedApp.Name}: device: {Build.Manufacturer} {Build.Model}, Android {Build.VERSION.Release} (API {(int)Build.VERSION.SdkInt}), " +
                $"{Resources!.DisplayMetrics!.WidthPixels}x{Resources.DisplayMetrics.HeightPixels} px at density {Resources.DisplayMetrics.Density}, " +
                $"{display?.RefreshRate:F0} Hz (up to {display?.GetSupportedModes()?.Max(m => m.RefreshRate):F0})");
        }
        PackedApp.Prepare(this);
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Color.Black);
        _root.SetOnApplyWindowInsetsListener(new SafeArea());
        var view = new UiSurfaceView(this);
        view.ThreeFingers += ShareLog;
        AndroidPlatform.View = view;
        UiHost.PlatformFactory = () => new AndroidPlatform();
        _root.AddView(view);
        SetContentView(_root);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _visible = true;
        if (!_failed && _thread?.IsAlive != true)
            Start();
    }

    protected override void OnPause()
    {
        _visible = false;
        base.OnPause();
    }

    private void Start()
    {
        _thread = new Thread(() =>
        {
            int code;
            string failure = null;
            try
            {
                code = PackedApp.Run();
            }
            catch (Exception e)
            {
                (code, failure) = (1, e.ToString());
                Console.WriteLine($"{PackedApp.Name}: {failure}");
            }
            RunOnUiThread(() => Ended(code, failure));
        }, AppStack) { Name = PackedApp.Name, IsBackground = true };
        _thread.Start();
    }

    /// <summary>An app that stopped by itself while shown closes the APK; one that failed shows why.</summary>
    private void Ended(int code, string failure)
    {
        if (code == 0 && failure == null)
        {
            if (_visible)
                Finish();
            return;
        }
        _failed = true;
        var text = new TextView(this) { Text = $"{PackedApp.Name} stopped (exit code {code}). Tap with three fingers to share the log.\n\n{s_log.Tail(60)}", Typeface = Typeface.Monospace };
        text.SetTextColor(Color.White);
        text.SetTextIsSelectable(true);
        var scroll = new ScrollView(this);
        scroll.AddView(text);
        _root.RemoveAllViews();
        _root.AddView(scroll);
        scroll.Touch += (_, e) => e.Handled = e.Event?.ActionMasked == MotionEventActions.PointerDown && e.Event.PointerCount == 3 && ShareLogHandled();
    }

    private bool ShareLogHandled()
    {
        ShareLog();
        return true;
    }

    /// <summary>The log, metrics included, through Android's share sheet: to mail, a chat or a file.</summary>
    private void ShareLog()
    {
        var send = new Intent(Intent.ActionSend);
        send.SetType("text/plain");
        send.PutExtra(Intent.ExtraSubject, $"{PackedApp.Name} log");
        send.PutExtra(Intent.ExtraText, s_log.Tail());
        StartActivity(Intent.CreateChooser(send, $"Share the {PackedApp.Name} log"));
    }

    /// <summary>
    /// Content stays clear of the status and navigation bars, the cutout and the on-screen keyboard: Android draws edge to
    /// edge from API 35, so the window does not shrink for them by itself.
    /// </summary>
    private sealed class SafeArea : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                // Android 10: the bars and the keyboard are the system window's insets, the cutout apart.
                DisplayCutout cutout = insets.DisplayCutout;
                view.SetPadding(Math.Max(insets.SystemWindowInsetLeft, cutout?.SafeInsetLeft ?? 0), Math.Max(insets.SystemWindowInsetTop, cutout?.SafeInsetTop ?? 0),
                    Math.Max(insets.SystemWindowInsetRight, cutout?.SafeInsetRight ?? 0), Math.Max(insets.SystemWindowInsetBottom, cutout?.SafeInsetBottom ?? 0));
                return insets.ConsumeSystemWindowInsets()!;
            }
            Insets bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
            view.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            return WindowInsets.Consumed!;
        }
    }
}
