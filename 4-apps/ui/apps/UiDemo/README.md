# uidemo

uidemo is a tour of desktop UI built with Razor components. It has tabs of dashboards, forms, data, widgets and events.

It does not use a browser, WebView or JavaScript. Its own HTML and CSS engine draws everything through Vulkan.

The same files run on Linux and on Windows.

The layout adapts to the window: below about 960 px wide, side panes move under the main one. Below about 640 px (a phone), the paddings shrink, form rows and plans stack, and the grid hides its Kind and Memory columns, which the details pane still shows. On a short window, such as a phone held sideways, the header and tabs scroll away with the page.

## Requirements

- **The .NET 11 runtimes.** Install both:
  - the .NET Runtime 11;
  - the ASP.NET Core Runtime 11.

  Both are on Microsoft's .NET download page. Run `dotnet --list-runtimes` to check: it should list both `Microsoft.NETCore.App 11.0.x` and `Microsoft.AspNetCore.App 11.0.x`.
- **A GPU driver with Vulkan.** Current AMD, NVIDIA and Intel drivers include it.
- **Windows:** Windows 10 or 11, x64.
- **Linux:** a desktop session, either Wayland (GNOME, KDE) or X11 (Xfce, MATE, Cinnamon).

## Running

Unpack the archive. Then, in a terminal in the unpacked folder, run:

```
dotnet uidemo.dll
```

To stop the app, close the window or press Ctrl+C in the terminal.

If something the app needs is missing, the app says what is missing and how to install it, then stops. This covers Vulkan, the GPU driver, the desktop session, and the Wayland or X11 libraries.

To list everything the app found, set `OSNET_UI_CHECK=1` before starting it:
- on Linux: `OSNET_UI_CHECK=1 dotnet uidemo.dll`;
- on Windows: `set OSNET_UI_CHECK=1` first, then start the app.

## Android (preview)

uidemo also comes as an APK (`uidemo-….apk`) for Android 10 or later on a 64-bit phone with Vulkan 1.1. Install it, allowing installs from unknown sources when asked.

Tap to click, drag or fling to scroll, swipe sideways over a tab's content to switch tabs. The keyboard opens in a text field, without suggestions or autocorrect. Leaving the app restarts it. Tap with three fingers to share the app's log, with its performance figures, for a report.

## Known limitations

- **Windows:** the window's content does not update while you drag or resize it.
- **High-DPI screens (scaling above 100 %):** text is not sharp.
- **Copy and paste** works only inside the app.
- **Typing:** dead keys, compose sequences and input methods are not supported.

## Licences

The fonts in `fonts/` are the Liberation fonts, under the SIL Open Font License (`fonts/LICENSE`).
