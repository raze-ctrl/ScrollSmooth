# ScrollSmooth

Smooth, glide-style mouse wheel scrolling for every app on Windows.

Normal mouse wheels jump a few lines at a time. ScrollSmooth turns each notch into a short, smooth glide, so scrolling in your browser, Discord, File Explorer and everything else feels fluid. It runs quietly in the system tray.

## Download

1. Go to the [**latest release**](https://github.com/raze-ctrl/ScrollSmooth/releases/latest).
2. Under **Assets**, download **`ScrollSmooth.exe`**.
   You don't need the "Source code" files. Those are only for building the app yourself.
3. Put `ScrollSmooth.exe` somewhere it can stay, for example `C:\Tools\ScrollSmooth`, and double-click it.

That's it. There's no installer, and you don't need to install .NET or anything else. Everything is inside the one file (about 70 MB).

**Requirements:** Windows 11, 64-bit. It's built for Windows 11 and should also run on 64-bit Windows 10, but it hasn't been tested there.

## "Windows protected your PC" and other warnings

ScrollSmooth isn't code-signed yet, so Windows and browsers don't recognise it and may warn you:

- **Browser says the file is uncommon or may be dangerous:** choose **Keep**.
- **"Windows protected your PC"** (SmartScreen): click **More info**, then **Run anyway**.
- **"Smart App Control blocked an app"**: Smart App Control only allows signed apps, so ScrollSmooth can't run while it's on. You can turn it off in **Windows Security → App & browser control → Smart App Control settings**. On many PCs it can't be switched back on afterwards without resetting Windows, so only do this if you're comfortable with that.

Why it can look suspicious: to smooth scrolling everywhere, ScrollSmooth has to watch the mouse wheel system-wide and send its own smooth scroll steps in its place. Some security tools treat that kind of behaviour with caution.

## Using it

- **It starts in the tray.** After you open it, look for the ScrollSmooth icon by the clock. On Windows 11 it's often hidden behind the **^** arrow.
- **Settings:** double-click the tray icon, or right-click it and choose **Settings**.
- **Turn it on or off anywhere:** press **Ctrl + Alt + S**, including in games. You can change the shortcut in Settings.
- **Normal wheel when you need it:** hold **Ctrl**, **Shift** or **Alt** while scrolling to zoom or scroll sideways as usual.
- **Skip certain apps:** add games or apps to **Excluded apps** and they keep normal scrolling.
- **Start with Windows:** turn it on in the tray menu, or in Settings → About.

### Settings at a glance

| Setting | What it does |
|---|---|
| Presets | Snappy, Balanced or Buttery. Custom appears when you move the sliders yourself. |
| Glide smoothness | How long each scroll keeps gliding. |
| Scroll distance | How far each notch moves the page. |
| Max acceleration | Extra speed when you flick the wheel quickly. |
| Glide curve | Natural, Quick start or Steady. |
| Personalization | Light, dark or system theme, and your own accent color. |

The **Live test** panel on the Scroll feel page lets you feel each change as you make it.

## Updating

Download the new `ScrollSmooth.exe` and open it. If an older copy is already running, the new one closes it and takes its place automatically. Your settings are kept.

If you turned on **Start with Windows**, replace the old file in the same place, or turn the option off and on again in the new copy so Windows starts the right one.

## Uninstalling

1. Right-click the tray icon and choose **Exit**. If **Start with Windows** is on, turn it off first.
2. Delete `ScrollSmooth.exe`.
3. Optional: delete your settings folder, `%AppData%\ScrollSmooth`.

## Building from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/raze-ctrl/ScrollSmooth.git
cd ScrollSmooth
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist
```

The app is written to `dist\ScrollSmooth.exe`. For quick testing, run `dotnet run -- --settings` to start it with the settings window open.
