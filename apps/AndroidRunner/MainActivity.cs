using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using OsNet.Ui.Platform.Android;

namespace OsNet.AndroidRunner;

/// <summary>
/// The runner's one screen: the app chosen (by the <c>app</c> extra, the zip just opened, or the only one installed) full
/// screen in a <see cref="UiSurfaceView"/>, else the list of apps. The app runs on its own thread; it stops when its surface
/// goes (the runner leaves the screen) and starts again on return (Tech-Debt W22).
/// </summary>
[Activity(Name = "net.osnet.runner.MainActivity", Label = "os.net", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTask,
    Theme = "@android:style/Theme.Material.NoActionBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation | ConfigChanges.UiMode)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault], DataMimeType = "application/zip")]
public sealed class MainActivity : Activity
{
    /// <summary>The app thread's stack: a desktop main thread's, as the engine's recursive layout expects.</summary>
    private const int AppStack = 8 << 20;

    private static readonly ConsoleLog s_log = ConsoleLog.Install();

    private InstalledApps _apps;
    private FrameLayout _root;
    private string _app;
    private Thread _thread;
    private bool _visible;

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _apps = new InstalledApps(System.IO.Path.Combine(GetExternalFilesDir(null)!.AbsolutePath, "apps"));
        _root = new FrameLayout(this);
        _root.SetBackgroundColor(Color.Black);
        _root.SetOnApplyWindowInsetsListener(new SafeArea());
        SetContentView(_root);
        Choose(Intent);
    }

    protected override void OnNewIntent(Intent intent)
    {
        base.OnNewIntent(intent);
        if (_app == null)
            Choose(intent);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _visible = true;
        if (_app != null && _thread?.IsAlive != true)
            Start();
    }

    protected override void OnPause()
    {
        _visible = false;
        base.OnPause();
    }

    private void Choose(Intent intent)
    {
        string imported = null, problem = null;
        if (intent?.Action == Intent.ActionView && intent.Data is { } zip)
        {
            try
            {
                using Stream stream = ContentResolver!.OpenInputStream(zip);
                imported = _apps.Import(stream);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                problem = $"The zip was not imported: {e.Message}";
            }
        }
        IReadOnlyList<string> names = _apps.Names;
        string name = imported ?? intent?.GetStringExtra("app") ?? (names.Count == 1 && problem == null ? names[0] : null);
        if (name != null && names.Contains(name))
            Launch(name);
        else
            ShowList(names, problem ?? (name != null ? $"There is no app {name}." : null));
    }

    private void Launch(string name)
    {
        _app = name;
        var view = new UiSurfaceView(this);
        AndroidPlatform.View = view;
        _root.RemoveAllViews();
        _root.AddView(view);
        if (_visible)
            Start();
    }

    private void Start()
    {
        string name = _app;
        _thread = new Thread(() =>
        {
            int code;
            string failure = null;
            try
            {
                code = _apps.Run(name);
            }
            catch (Exception e)
            {
                (code, failure) = (1, e.ToString());
                Console.WriteLine($"{name}: {failure}");
            }
            RunOnUiThread(() => Ended(name, code, failure));
        }, AppStack) { Name = name, IsBackground = true };
        _thread.Start();
    }

    /// <summary>An app that stopped by itself while shown closes the runner; one that failed shows why.</summary>
    private void Ended(string name, int code, string failure)
    {
        if (code == 0 && failure == null)
        {
            if (_visible)
                Finish();
            return;
        }
        _app = null;
        _root.RemoveAllViews();
        _root.AddView(Scrolling(Text($"{name} stopped (exit code {code}).\n\n{s_log.Tail()}", monospace: true)));
    }

    private void ShowList(IReadOnlyList<string> names, string problem)
    {
        var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        list.SetPadding(32, 32, 32, 32);
        if (problem != null)
            list.AddView(Text(problem));
        list.AddView(Text(names.Count == 0
            ? $"No apps yet. Open an app's zip with this app, or copy its folder (with NAME.dll) to {_apps.Directory}/NAME, for example with adb push."
            : "Apps:"));
        foreach (string name in names)
        {
            var button = new Button(this) { Text = name };
            button.Click += (_, _) => Launch(name);
            list.AddView(button);
        }
        _root.RemoveAllViews();
        _root.AddView(Scrolling(list));
    }

    private TextView Text(string text, bool monospace = false)
    {
        var view = new TextView(this) { Text = text };
        view.SetTextColor(Color.White);
        view.SetTextIsSelectable(true);
        if (monospace)
            view.Typeface = Typeface.Monospace;
        return view;
    }

    private ScrollView Scrolling(View content)
    {
        var scroll = new ScrollView(this);
        scroll.AddView(content);
        return scroll;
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
