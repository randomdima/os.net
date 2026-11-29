using Android.Content.PM;
using Android.Graphics;
using Android.Views;
using Android.Widget;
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

    private static ConsoleLog s_log;

    private FrameLayout _root;
    private Thread _thread;
    private bool _visible, _failed;

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        s_log ??= ConsoleLog.Install();                        // before anything prints: a field initialiser would run only at its first use
        PackedApp.Prepare(this);
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Color.Black);
        _root.SetOnApplyWindowInsetsListener(new SafeArea());
        var view = new UiSurfaceView(this);
        AndroidPlatform.View = view;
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
        var text = new TextView(this) { Text = $"{PackedApp.Name} stopped (exit code {code}).\n\n{s_log.Tail()}", Typeface = Typeface.Monospace };
        text.SetTextColor(Color.White);
        text.SetTextIsSelectable(true);
        var scroll = new ScrollView(this);
        scroll.AddView(text);
        _root.RemoveAllViews();
        _root.AddView(scroll);
    }

    /// <summary>Content stays clear of the status and navigation bars and the cutout: Android draws edge to edge from API 35.</summary>
    private sealed class SafeArea : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            Insets bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            view.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            return WindowInsets.Consumed!;
        }
    }
}
