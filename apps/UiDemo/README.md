# uidemo

uidemo is a tour of desktop UI built with Razor components. It has tabs of dashboards, forms, data, widgets and events.

It does not use a browser, WebView or JavaScript. Its own HTML and CSS engine draws everything through Vulkan.

The same files run on Linux and on Windows.

## Requirements

- **The .NET 11 runtimes.** Install both:
  - the .NET Runtime 11;
  - the ASP.NET Core Runtime 11.

  Both are on Microsoft's .NET download page. Run `dotnet --list-runtimes` to check: it should list both `Microsoft.NETCore.App 11.0.x` and `Microsoft.AspNetCore.App 11.0.x`.
- **A GPU driver with Vulkan.** Current AMD, NVIDIA and Intel drivers include it.
- **Windows:** Windows 10 or 11, x64.
- **Linux:** a Wayland desktop session, such as GNOME or KDE.

## Running

Unpack the archive. Then, in a terminal in the unpacked folder, run:

```
dotnet uidemo.dll
```

To stop the app, close the window or press Ctrl+C in the terminal.

If something the app needs is missing, the app says what is missing and how to install it, then stops. This covers Vulkan, the GPU driver, the Wayland libraries and a Wayland session.

To list everything the app found, set `OSNET_UI_CHECK=1` before starting it:
- on Linux: `OSNET_UI_CHECK=1 dotnet uidemo.dll`;
- on Windows: `set OSNET_UI_CHECK=1` first, then start the app.

## Known limitations

- **Linux:** an X11-only session is not supported.
- **Windows:** the window's content does not update while you drag or resize it.
- **High-DPI screens (scaling above 100 %):** text is not sharp.
- **Copy and paste** works only inside the app.
- **Typing:** dead keys, compose sequences and input methods are not supported.

## Licences

The fonts in `fonts/` are the Liberation fonts, under the SIL Open Font License (`fonts/LICENSE`).
