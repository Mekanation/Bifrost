# Game patches

The launcher can bring the game files up to date from a server's website when the player presses Play.

## For server admins

1. Make your signing key once: `Bifrost.PatchTool keygen <folder>`. Keep the private key secret and backed up.
2. Copy `PatchPublicKey.pem` over `Bifrost.Core/Data/PatchPublicKey.pem` and build the launcher.
3. Build a release from the master patch data: `Bifrost.PatchTool package <patchdata folder> <release folder> <private key>`.
4. Upload the whole release folder to your website over HTTPS.
5. Put the folder's address in `DefaultServerPatchUrl` in `Bifrost.Core/Models/ServerInfo.cs` before building, so
   existing players need to change nothing. It applies to the default server's entry only. Other entries use
   whatever is typed in their **Patch URL** box.

The server still needs its own matching data changes. Release numbers must only go up; to undo a change,
publish a new release without it.

## What the launcher does

- Accepts only releases signed with the key it was built with. Nothing downloaded is run as a script.
- Builds new files from the player's own originals, checks every hash, and keeps the originals next to them.
- Leaves alone files that something else changed, and refuses to patch while the game is running.
- Applies data updates automatically. UI scale, movable panels and the loot filter are off until the player
  turns them on (Options, Bifrost) and need the 64-bit game.
- Restores the originals for servers without a Patch URL, or from the Restore button.
- If an update fails, tells the player and lets them play anyway.

The launcher trusts one key, so only that key's owner can publish patches for it. The executable patches change
program code: whoever holds the private key can change what runs on players' computers.

## Publishing .sip edits

`Bifrost.PatchTool sipdiff <unmodified .sip> <edited .sip> <output folder> --key <private key>` compares the two archives
entry by entry and writes a small signed patch (changed entries as edits, added entries, removed entries). The launcher
backs up the player's original (`<file>.original`), rebuilds the file from it, checks the hash and keeps the backup for
Restore / Uninstall Server. A release may contain only `.sip` patches (no executable section).
