# Build the 6.3 Windows launcher

From the repository root, build on 64-bit Windows with Windows PowerShell and .NET Framework 4.8 installed.

```powershell
& .\releases\6.3\build.ps1 -Configuration Release
```

The executable is written to `releases/6.3/build/Release/Nioh-HinoEnma-1.0.0-beta.6.3-windows-x64.exe`. The script checks the executable's version and runs its offline self-tests. The published build has product version `1.0.0-beta.6.3` and file version `1.0.0.86`.

The C# sources and application manifest are in `launcher/`. The compiler embeds `data/wing63.bin.gz`, which contains the forward and reverse changes for the game's wing resources. The digest and affected ranges are listed in `data/wing63-manifest.json`. All inputs needed for a normal build are included.
