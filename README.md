<img src="assets/icon.svg" width="64" height="64" alt="">

# Rubinite Vita

A work in progress: [Rubinite](https://store.steampowered.com/app/1845250/) on a PS Vita.
A pipeline takes the Steam release (Unity 6000.3.23f1, Mono) and rebuilds it as a Unity 2018.2 project, since 2018.2 is the last Unity with a PS Vita build module, then builds that for the Vita without the Unity editor.
It is forked from [Huntdown's port](https://github.com/xob0t/huntdown-vita), and takes from [Crow Country's](https://github.com/xob0t/crow-country-vita), Butcher's and Terminator 2D: NO FATE's where they fit.

There are no game files in this repository.
You bring your own copy, and the pipeline only reads it.

**It isn't finished.**
[docs/status.md](docs/status.md) says how far it gets.

## Building

You need Windows 10 or 11 on x64, Rubinite from Steam, and about 10 GB of free disk space.

Put this folder at a short path, such as `C:\rubinite`, and keep the path short.
Unity's IL2CPP can't open its own files from a folder whose path is longer than 72 characters, and a folder on a OneDrive desktop or under Downloads can be that deep.
The build checks this before it starts.
From the folder, run:

```powershell
uv run build.py
```

The rest of the docs still describe Huntdown's pipeline in many places; they are being rewritten for Rubinite.
[docs/worktrees.md](docs/worktrees.md) covers agents working in git worktrees, and the console helper scripts in `tools/console`.

## License

The pipeline is MIT-licensed ([LICENSE](LICENSE)).
The USCSandbox patches in `tools/downgrade/patches` are GPL-3.0, like the code they change ([THIRD_PARTY_NOTICES](THIRD_PARTY_NOTICES)).
The AssetRipper patch there is GPL-3.0, like AssetRipper.
