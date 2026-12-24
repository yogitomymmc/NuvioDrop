# NuvioDrop custom Windows installer

The WPF application in this folder provides the branded setup window. The desktop application remains WinUI 3. Setup embeds a complete, self-contained application installer built with Inno Setup 6.7.0. No application files are downloaded during installation.

From the `windows` folder run

```powershell
powershell -ExecutionPolicy Bypass -File Build-CustomInstaller.ps1 -InnoCompiler "C:\path\to\ISCC.exe"
```

The output is `Builds/Installer-0.9.3/NuvioDrop-Setup-0.9.3-Custom-x64.exe`. Building requires .NET SDK 10, Windows SDK and Inno Setup. The first build restores dependencies from NuGet.

`Assets/TransferHero.png` is the exact user-provided artwork. Its SHA-256 is `A7C5FD483FF9E2914DAF77BA3C599173C0979C0BBF2C1119520E85B92922799C`. The viewport crops and fades the image without modifying that file.

`InstallRunner` extracts the embedded engine into a private temporary directory and verifies its SHA-256 before execution. It forwards the folder and shortcut choices. The engine writes real progress percentages to a private file. Cancellation creates a request file and uses Inno's cancellation path to roll back the installation. Setup waits for that process to exit before allowing another attempt. The persistent engine log is saved in `%LOCALAPPDATA%/NuvioDrop/Logs`.

Inno ignores close requests when its wizard is hidden. On cancellation the script briefly makes that native window transparent, offscreen and nonactivating, invokes its normal close handler synchronously, then hides it. This preserves the engine's rollback behavior while the user continues to see the branded window. The engine is never forcefully terminated.

The relevant implementation is documented in [Inno event functions](https://jrsoftware.org/inno-setup/documentation/topic_scriptevents.htm) and [the upstream close handler](https://github.com/jrsoftware/issrc/blob/is-6_7_0/Projects/Src/Setup.MainForm.pas).

For isolated verification build with `-InstallerTest`. That build uses a different AppId, startup value and shortcut group. It alone accepts

```powershell
NuvioDrop-Setup.exe --smoke --dir "C:\test\NuvioDrop" --result "C:\test\result.json"
NuvioDrop-Setup.exe --smoke --dir "C:\test\Cancelled" --result "C:\test\cancel.json" --cancel
```

Smoke tests perform actual installation or cancellation and do not launch the installed application. Result JSON includes observed progress and the engine exit code. Production builds ignore smoke commands. `--capture "C:\path\preview.png"` exports the welcome window without installing anything.

The installer is currently unsigned. An installed .NET runtime is not required.
