# Playnite 11 Port Check

Shows Playnite add-on makers what they have to change for Playnite 11.

> **Early version.** Playnite 11 isn't released yet. This tool is based on an early test version of it (SDK 11.0.0-alpha14), so the list will change as Playnite 11 does. Treat the report as a head start, not a final answer.

Point it at the source code of an add-on made for Playnite 10. It makes one report: every part of the old Playnite SDK your add-on uses, what replaced it, and the file and line of each use. You can tick things off as you go.

- It only reads your add-on. It changes nothing in it.
- It sends nothing anywhere and downloads nothing.
- It's free, under the MIT license.

## Use it

You need Windows and the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0). If you build add-ons for Playnite 11, you already have it.

Get `PortCheck-0.1.0.zip` from the Releases page and unpack it. Drop your add-on's source folder on `PortCheck.exe`, or run:

```
PortCheck C:\path\to\MyAddon --open
```

| Option | What it does |
|---|---|
| `--out <file>` | Where to save the report. Without it, the report goes in the current folder. |
| `--json <file>` | Also saves the results as JSON. |
| `--sdk <file>` | Compares with another `Playnite.SDK.dll`, for example a newer Playnite 11 alpha. |
| `--open` | Opens the report when it's done. |

If the report says some packages weren't found, build your add-on once and check again. The tool looks for them in your NuGet folder.

## What it checks

- Every use of the Playnite 10 SDK (6.20) in your C# code, compared with the Playnite 11 SDK (11.0.0-alpha14).
- Methods that have to become async.
- `extension.yaml`, the project file, and XAML that uses Playnite's names.
- A short list of .NET changes that often break add-ons.
- PowerShell add-ons, which Playnite 11 doesn't support.

## What it can't do

- It doesn't change your code.
- It compares names and types. It can't see changes in how something behaves.
- Themes aren't checked.
- Playnite 11 is still an alpha, so things will move. Use `--sdk` with the newest SDK. The advice was written for alpha14; if a newer SDK drops something, the report says so.
- "No replacement found" means none was found in that SDK. One may still come.

## How it was tested

It was run on five public collections of add-ons, about 2,100 C# files. For four of them, the same code was also compiled against the Playnite 11 SDK and the compiler's view was compared with the tool's. The check is in `test`, and `PortCheck --selftest` confirms that every replacement it suggests exists in the SDK.

## Build it

```
dotnet publish src -c Release
```

## Credits

By Fableweld. Not made or endorsed by the Playnite project. It includes Playnite's two SDK files and Microsoft's Roslyn compiler, all under the MIT license. See `THIRD-PARTY.md`.
