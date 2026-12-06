# Setting up launcher game patches (for server admins)

The launcher can update players' game files when they press **Play**. You create a signing key, build the launcher with it, package the patch files and upload them to your website.

Launcher code: https://github.com/Mekanation/Bifrost/tree/game-patches

## What you need

- Git
- .NET 8 SDK
- The patch data: the `patchdata` folder inside `MHO Master Patch` (sent separately, not in the repo)

The first build downloads packages from nuget.org. All commands are for PowerShell.

## 1. Get the code

```powershell
git clone -b game-patches https://github.com/Mekanation/Bifrost.git
cd Bifrost
```

## 2. Create the signing key (once)

```powershell
dotnet run --project Bifrost.PatchTool -- keygen C:\mho-keys
```

This makes two files:

| File | What to do with it |
|---|---|
| `patch-private-key.pem` | Keep it secret and backed up. Never upload or commit it. |
| `PatchPublicKey.pem` | Goes into the launcher (step 3). |

**The private key is important.** It is not password-protected, and the patches change the game program. Anyone who has this key and can change your patch host can change what runs on players' computers. If you lose it, you have to make a new key and send players a new launcher.

## 3. Put the public key and patch address into the launcher

```powershell
copy C:\mho-keys\PatchPublicKey.pem Bifrost.Core\Data\PatchPublicKey.pem
```

In `Bifrost.Core\Models\ServerInfo.cs`, set the web folder where you will host the patches:

```csharp
public const string DefaultServerPatchUrl = "https://mhtahiti.com/patches/";
```

That address is only an example. It applies to the default server entry, so players who already have it saved don't need to change anything.

## 4. Build the launcher

```powershell
dotnet publish Bifrost.Avalonia\Bifrost.Avalonia.csproj -c Release -o launcher
```

Players need the .NET 8 runtime for this build. To include it in the launcher instead, add `-r win-x64 --self-contained`.

## 5. Package the patch files

```powershell
dotnet run --project Bifrost.PatchTool -- package "C:\path\to\MHO Master Patch\patchdata" C:\mho-release C:\mho-keys\patch-private-key.pem
```

Upload **everything in `C:\mho-release`** to the web folder from step 3. Do not upload the keys.

## Publishing your own .sip edits (Calligraphy and others)

If you change the game's data with OpenCalligraphy, you do not send players the whole file. You make a small patch from your edit, and the launcher applies it to the player's own unmodified file.

1. Keep a copy of the **unmodified** `Calligraphy.sip` (the game's original) and save your edited one separately.
2. Double-click `Make SIP release.bat` and give it the unmodified file, your edited file and your private key. Or run:

```powershell
Bifrost.PatchTool sipdiff "C:\orig\Calligraphy.sip" "C:\mine\Calligraphy.sip" C:\mho-release --key C:\mho-keys\patch-private-key.pem
```

3. Upload everything in the release folder to your patch address (step 3 above). Players download only the patch (usually a few KB to a few MB), not the `.sip`.

You do not need the .NET SDK or a build for this step. `prebuilt\patchtool\Bifrost.PatchTool.exe` is in the repo and only needs the .NET 8 runtime. `prebuilt\Make SIP release.bat` runs it for you.

Every time you change your edits, run it again with the same unmodified file and a new edited file. Release numbers go up by themselves.

It works for any `.sip` under `Data/Game/` (add `--path Data/Game/mu_cdata.sip` for a file other than `Calligraphy.sip`). Edits, new entries and removed entries are all handled.

If you also publish the client patches (UI scale, panels, loot filter), make the `.sip` patch first without `--key`, then add it to the normal release:

```powershell
Bifrost.PatchTool sipdiff "C:\orig\Calligraphy.sip" "C:\mine\Calligraphy.sip" C:\mho-sip
Bifrost.PatchTool package "C:\path	o\MHO Master Patch\patchdata" C:\mho-release C:\mho-keys\patch-private-key.pem --sip C:\mho-sip
```

The master patch data already patches `Calligraphy.sip` itself. One release cannot patch the same file twice, so use one or the other for that file.

What the launcher does when a player presses Play:

- Only accepts the release if it is signed with your key and the player's `.sip` is the unmodified one your patch was made from.
- Saves the original first, as `Calligraphy.sip.original` next to it, then builds the patched file from that original.
- Leaves the file alone and says why if it is not the expected original (for example after another mod).

**Uninstall Server** (Manage window) puts back the original game program and every `.sip` the launcher patched, then turns game updates off. Loot filter settings files are not touched.

The game program does not need to change for `.sip` edits. A `.sip`-only release leaves the player's program as it is (or puts it back to the original if an earlier release had patched it).

## Test locally first

Do steps 2 to 5 with a test key. Then, if you have Python, serve the release from your own PC:

```powershell
python -m http.server 8000 --directory C:\mho-release
```

In the launcher, click **Manage**, edit your test server and set **Patch URL** to `http://localhost:8000/`.

Plain `http` only works for `localhost`. A patch host on another machine needs `https`.

Test on a spare copy of the game if you can.

Things to check:

1. Press **Play** with default options. The data changes should apply.
2. In **Options > Bifrost > Game Patches**, turn on UI scale, movable panels or the loot filter, then press Play. (64-bit game only.)
3. Use **Restore Original Game Files**. This also turns game updates off until you tick them again.
4. Switch to a server with no Patch URL and press Play. The original files should come back.
5. Stop the web server and press Play. You should get a message and still be able to play.

## Releasing changes later

Rerun step 5 with the new patch data and upload it. Release numbers are set from the date and time, and the launcher refuses a number older than one it has already used. To undo a change, publish a new release without it.

The launcher only needs rebuilding if the key or patch address changes.

## Also needed

- **Server data:** the server needs its matching data changes, or the server and the players' games will disagree.
- **One-time download:** players need to get the new launcher once.
- **Game version:** the patches are made for the 2.16a game files. The launcher won't patch other versions.

## How the launcher protects players

- Accepts only releases signed with the key it was built with.
- Runs nothing it downloads as a script.
- Builds patched files from the player's own originals, checks every hash and keeps the originals.
- Leaves alone files that something else changed, and won't patch while the game is running.

## Test status

- **Passed:** the build, plus 18 automated tests of patching, restoring, refusing bad releases and downloading from a web server on the same PC. These ran on a temporary copy of the game files.
- **Not tested yet:** pressing Play in the new launcher, the new options in use, and downloading from a real `https` host.
- **In-game, from the earlier standalone patcher:** login, `/loot`, `/ui` and dragging worked. The loot filter actually hiding drops and the new data in tooltips, vendors and crafting have not been checked.
