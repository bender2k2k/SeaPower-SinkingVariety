# Sinking Variety for Sea Power

Ships in Sea Power no longer all go down the same way: list, capsize, bow first, stern first, breaking in two.

- **Steam Workshop:** https://steamcommunity.com/sharedfiles/filedetails/?id=3832310913
- **Version:** 0.4.2
- **Requires:** Anchor Chain
- **Manual:** [docs/MANUAL.md](docs/MANUAL.md)

This repository holds the source code of `SinkingVariety.dll`, `SinkingVariety.BreakInTwo.dll`. To play, subscribe on the Workshop: you do not need anything from here.

## Building

You need the .NET SDK 10 (see `global.json`), Sea Power with BepInEx 5, and Anchor Chain from the Workshop.

```
dotnet build src/SinkingVariety.BreakInTwo/SinkingVariety.BreakInTwo.csproj -c Release
```

If the game is not in the default Steam folder:

```
dotnet build src/SinkingVariety.BreakInTwo/SinkingVariety.BreakInTwo.csproj -c Release /p:GameDir="D:\SteamLibrary\steamapps\common\Sea Power"
```

The result is in `src/<project>/bin/Release/netstandard2.1/`. The build is deterministic: the same source, the same game and Anchor Chain versions and the same SDK give the same file. No game, BepInEx or Anchor Chain files are included here; they are read from your own installation.

## Published builds

The DLL on the Workshop is the one this source gives. Its SHA-256:

| Version | File | SHA-256 |
|---|---|---|
| 0.4.2 | `SinkingVariety.dll` | `16cdd1d3f808dd6639657c20725136af5dbcd3b141df3dd13d5d644142c1f62f` |
| 0.4.2 | `SinkingVariety.BreakInTwo.dll` | `e2e076bea56ae65f1b7df90948d5f68155817cdf64c83e49324955530db68219` |

## License

[MIT](LICENSE). Sea Power is by Triassic Games and published by MicroProse; this is an unofficial mod.
