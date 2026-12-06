using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Bifrost.Core.Serialization;

namespace Bifrost.Core.Patching
{
    public class PatchOptions
    {
        public bool UiScale { get; set; }
        public bool MovablePanels { get; set; }
        public bool LootFilter { get; set; }

        public string ExecutableVariant
        {
            get
            {
                if (UiScale == false && MovablePanels == false && LootFilter == false)
                    return null;

                // Panels and the loot filter are built on top of the UI scale
                return "ui" + (MovablePanels ? "_drag" : string.Empty) + (LootFilter ? "_loot" : string.Empty);
            }
        }
    }

    public class PatchResult
    {
        public bool Success { get; init; }
        public int FilesChanged { get; init; }
        public string Message { get; init; } = string.Empty;

        internal static PatchResult Ok(int changed, string message = "") => new() { Success = true, FilesChanged = changed, Message = message };
        internal static PatchResult Fail(string message, int changed = 0) => new() { Success = false, FilesChanged = changed, Message = message };
    }

    /// <summary>
    /// Brings the game files in line with the selected server's signed release, or puts the originals back.
    /// Everything is checked and built before any game file is replaced.
    /// </summary>
    public class GamePatcher
    {
        private const string ManifestFileName = "manifest.json";
        private const string SignatureFileName = "manifest.sig";
        private const string StateFileName = "Bifrost.PatchState.json";
        private const string ExecutableRelativePath = "UnrealEngine3/Binaries/Win64/MarvelHeroesOmega.exe";
        private const string PackageRelativePath = "UnrealEngine3/MarvelGame/CookedPCConsole/MarvelGame.upk";

        private const int MaxManifestBytes = 1024 * 1024;
        private const int MaxDeltaBytes = 32 * 1024 * 1024;

        private readonly string _gameDirectory;
        private readonly string _publicKeyPem;

        public GamePatcher(string gameDirectory, string publicKeyPem)
        {
            _gameDirectory = Path.GetFullPath(gameDirectory);
            _publicKeyPem = publicKeyPem;
        }

        /// <summary>
        /// The key built into this launcher. Empty means updates are not set up.
        /// </summary>
        public static string BuiltInPublicKey()
        {
            using Stream stream = typeof(GamePatcher).Assembly.GetManifestResourceStream("Bifrost.Core.Data.PatchPublicKey.pem");
            if (stream == null)
                return string.Empty;

            using StreamReader reader = new(stream);
            string pem = reader.ReadToEnd();
            return pem.Contains("BEGIN PUBLIC KEY") ? pem : string.Empty;
        }

        private sealed class Change
        {
            public string RelativePath;
            public string FullPath;
            public string BackupPath;
            public string OriginalSha256;
            public string TargetSha256;
            public byte[] Content;
        }

        /// <summary>
        /// Updates the game for a server. A server without a patch URL gets the original files.
        /// </summary>
        public PatchResult Update(string patchUrl, PatchOptions options, IPatchSource source = null)
        {
            try
            {
                patchUrl = patchUrl?.Trim() ?? string.Empty;
                PatchState state = LoadState();

                if (patchUrl.Length == 0)
                    return Restore();

                source ??= HttpPatchSource.Create(patchUrl);

                PatchManifest manifest;
                try
                {
                    if (source == null)
                        throw new InvalidDataException("The patch address must start with https://");

                    if (string.IsNullOrEmpty(_publicKeyPem))
                        throw new InvalidDataException("This launcher was built without an update key.");

                    manifest = FetchManifest(source);

                    if (state.LatestRelease.TryGetValue(patchUrl, out long latest) && manifest.Release < latest)
                        throw new InvalidDataException("The server offered an older release than before.");
                }
                catch (Exception e)
                {
                    // Never leave one server's files in place while playing on another
                    if (state.Files.Count > 0 && state.PatchUrl != patchUrl)
                    {
                        PatchResult restored = Restore();
                        return PatchResult.Fail($"Could not check for updates: {e.Message}\n{restored.Message}", restored.FilesChanged);
                    }

                    return PatchResult.Fail($"Could not check for updates: {e.Message}\nThe game files were left as they are.");
                }

                PatchResult result;
                try
                {
                    result = ApplyManifest(manifest, source, patchUrl, options ?? new(), state);
                }
                catch (Exception e)
                {
                    result = PatchResult.Fail($"The game could not be updated: {e.Message}");
                }

                // The same rule when the update itself fails after switching servers
                if (result.Success == false)
                {
                    PatchState after = LoadState();
                    if (after.Files.Count > 0 && after.PatchUrl != patchUrl)
                    {
                        PatchResult restored = Restore();
                        return PatchResult.Fail($"{result.Message}\n{restored.Message}", restored.FilesChanged);
                    }
                }

                return result;
            }
            catch (Exception e)
            {
                return PatchResult.Fail($"The game could not be updated: {e.Message}");
            }
        }

        /// <summary>
        /// Puts back every file the launcher changed.
        /// </summary>
        public PatchResult Restore()
        {
            try
            {
                PatchState state = LoadState();
                if (state.Files.Count == 0)
                    return PatchResult.Ok(0);

                if (IsGameRunning())
                    return PatchResult.Fail("Close the game first.");

                List<Change> changes = new();
                List<string> skipped = new();

                foreach ((string relativePath, PatchedFileState file) in state.Files)
                {
                    string fullPath = Resolve(relativePath);
                    string backupPath = BackupPathFor(fullPath);
                    string current = HashFile(fullPath);

                    if (current == file.OriginalSha256)
                        continue;

                    // Changed by something else (a game repair, another tool): not ours to overwrite
                    if (file.PatchedSha256.Contains(current) == false || HashFile(backupPath) != file.OriginalSha256)
                    {
                        skipped.Add(Path.GetFileName(fullPath));
                        continue;
                    }

                    changes.Add(new()
                    {
                        RelativePath = relativePath,
                        FullPath = fullPath,
                        BackupPath = backupPath,
                        OriginalSha256 = file.OriginalSha256,
                        TargetSha256 = file.OriginalSha256,
                        Content = File.ReadAllBytes(backupPath),
                    });
                }

                Commit(changes);

                state.Files.Clear();
                state.PatchUrl = string.Empty;
                SaveState(state);

                return skipped.Count == 0
                    ? PatchResult.Ok(changes.Count, "Original game files restored.")
                    : PatchResult.Fail($"These files were changed by something else and were left alone: {string.Join(", ", skipped)}", changes.Count);
            }
            catch (Exception e)
            {
                return PatchResult.Fail($"Could not restore the game files: {e.Message}");
            }
        }

        private PatchManifest FetchManifest(IPatchSource source)
        {
            byte[] manifestBytes = source.Get(ManifestFileName, MaxManifestBytes);
            byte[] signature = source.Get(SignatureFileName, 1024);

            using ECDsa key = ECDsa.Create();
            key.ImportFromPem(_publicKeyPem);
            if (key.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256) == false)
                throw new InvalidDataException("The update is not signed with the expected key.");

            PatchManifest manifest = JsonSerializer.Deserialize(manifestBytes, JsonContext.Default.PatchManifest);
            if (manifest == null || manifest.Format != PatchManifest.CurrentFormat)
                throw new InvalidDataException("This launcher does not understand the update. A newer launcher may be needed.");

            return manifest;
        }

        private PatchResult ApplyManifest(PatchManifest manifest, IPatchSource source, string patchUrl, PatchOptions options, PatchState state)
        {
            if (HashFile(Resolve(PackageRelativePath)) != manifest.GamePackageSha256)
                return PatchResult.Fail("This game version is not the one the update was made for. Nothing was changed.");

            List<Change> changes = new();
            Dictionary<string, PatchedFileState> newState = new();

            // Executable. A release can be data files only (a server that just changes its .sip files):
            // then a program patched by an earlier release is put back by the loop further down.
            PatchExecutable exe = manifest.Executable;
            if (exe != null)
            {
                PatchVariant variant = null;
                string variantName = options.ExecutableVariant;
                if (variantName != null && exe.Variants.TryGetValue(variantName, out variant) == false)
                    return PatchResult.Fail("The server's update does not include the selected interface options.");

                HashSet<string> knownExe = [.. exe.Variants.Values.Select(v => v.Sha256), .. exe.OlderSha256];
                Plan(ExecutableRelativePath, "plain", exe.OriginalSha256, knownExe, variant?.Sha256, variant?.Delta, variant?.DeltaSha256,
                    source, state, changes, newState);
            }

            // Data files
            foreach (PatchFile file in manifest.DataFiles)
            {
                string relativePath = file.Path.Replace('\\', '/');
                if (relativePath.StartsWith("Data/Game/", StringComparison.OrdinalIgnoreCase) == false || relativePath.Contains("..") || relativePath.EndsWith(".sip.original", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The update tried to change a file outside the game data: {file.Path}");

                HashSet<string> known = [file.Sha256, .. file.OlderSha256];
                Plan(relativePath, file.Type, file.OriginalSha256, known, file.Sha256, file.Delta, file.DeltaSha256,
                    source, state, changes, newState);
            }

            // Files an earlier release changed that this one no longer mentions go back to original
            foreach ((string relativePath, PatchedFileState file) in state.Files)
            {
                if (newState.ContainsKey(relativePath) ||
                    (exe != null && relativePath == ExecutableRelativePath) ||
                    manifest.DataFiles.Any(f => f.Path.Replace('\\', '/') == relativePath))
                    continue;

                Plan(relativePath, "plain", file.OriginalSha256, [.. file.PatchedSha256], null, null, null,
                    source, state, changes, newState);
            }

            if (changes.Count > 0 && IsGameRunning())
                return PatchResult.Fail("The game is running, so it was not updated.");

            // Record intent first: if we are interrupted, restore still knows what may have changed
            PatchState pending = new() { PatchUrl = patchUrl, LatestRelease = state.LatestRelease };
            foreach ((string path, PatchedFileState file) in state.Files)
                pending.Files[path] = file;
            foreach ((string path, PatchedFileState file) in newState)
                pending.Files[path] = file;
            pending.LatestRelease[patchUrl] = manifest.Release;
            SaveState(pending);

            Commit(changes);

            pending.Files = newState;
            SaveState(pending);

            return PatchResult.Ok(changes.Count);
        }

        // Works out what one file needs. A null target means the original.
        private void Plan(string relativePath, string type, string originalSha256, HashSet<string> known, string targetSha256,
            string delta, string deltaSha256, IPatchSource source, PatchState state, List<Change> changes,
            Dictionary<string, PatchedFileState> newState)
        {
            string fullPath = Resolve(relativePath);
            string backupPath = BackupPathFor(fullPath);
            string current = HashFile(fullPath);
            bool wantsOriginal = targetSha256 == null;
            targetSha256 ??= originalSha256;

            if (state.Files.TryGetValue(relativePath, out PatchedFileState previous))
                known.UnionWith(previous.PatchedSha256);

            // Someone else's change to a file we do not need to patch is left alone
            if (current != originalSha256 && known.Contains(current) == false)
            {
                if (wantsOriginal)
                    return;

                throw new InvalidDataException($"{Path.GetFileName(fullPath)} has been changed by something else. Verify the game files.");
            }

            if (targetSha256 != originalSha256)
            {
                List<string> patched = [targetSha256];
                if (current != originalSha256 && current != targetSha256)
                    patched.Add(current);

                newState[relativePath] = new() { OriginalSha256 = originalSha256, PatchedSha256 = patched };
            }

            if (current == targetSha256)
                return;

            bool haveBackup = File.Exists(backupPath);
            if (haveBackup && HashFile(backupPath) != originalSha256)
                throw new InvalidDataException($"{Path.GetFileName(backupPath)} is not the original file.");

            if (haveBackup == false)
            {
                if (current != originalSha256)
                    throw new InvalidDataException($"There is no saved original for {Path.GetFileName(fullPath)}. Verify the game files.");

                File.Copy(fullPath, backupPath, false);
                if (HashFile(backupPath) != originalSha256)
                    throw new IOException($"The backup of {Path.GetFileName(fullPath)} failed.");
            }

            byte[] content = File.ReadAllBytes(backupPath);
            if (targetSha256 != originalSha256)
            {
                byte[] patch = GetDelta(source, delta, deltaSha256);
                content = type switch
                {
                    "plain" => PatchData.Apply(content, patch),
                    "pak" => PatchData.ApplyPak(content, patch),
                    "sip" => SipPatch.Apply(content, patch),
                    _ => throw new InvalidDataException("This launcher does not understand the update."),
                };
            }

            if (Hash(content) != targetSha256)
                throw new InvalidDataException($"The new {Path.GetFileName(fullPath)} did not pass the check.");

            changes.Add(new()
            {
                RelativePath = relativePath,
                FullPath = fullPath,
                BackupPath = backupPath,
                OriginalSha256 = originalSha256,
                TargetSha256 = targetSha256,
                Content = content,
            });
        }

        private static byte[] GetDelta(IPatchSource source, string name, string sha256)
        {
            if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || name.Contains(".."))
                throw new InvalidDataException("Bad file name in the update.");

            byte[] delta = source.Get(name, MaxDeltaBytes);
            if (Hash(delta) != sha256)
                throw new InvalidDataException($"{name} was damaged or altered in transit.");

            return delta;
        }

        private static void Commit(List<Change> changes)
        {
            const string TempSuffix = ".patching.tmp";

            try
            {
                foreach (Change change in changes)
                {
                    File.WriteAllBytes(change.FullPath + TempSuffix, change.Content);
                    if (HashFile(change.FullPath + TempSuffix) != change.TargetSha256)
                        throw new IOException($"Writing {Path.GetFileName(change.FullPath)} failed.");
                }

                foreach (Change change in changes)
                    File.Move(change.FullPath + TempSuffix, change.FullPath, true);
            }
            finally
            {
                foreach (Change change in changes)
                {
                    if (File.Exists(change.FullPath + TempSuffix))
                        File.Delete(change.FullPath + TempSuffix);
                }
            }
        }

        private string Resolve(string relativePath)
        {
            string fullPath = Path.GetFullPath(Path.Combine(_gameDirectory, relativePath));
            string root = Path.TrimEndingDirectorySeparator(_gameDirectory) + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) == false)
                throw new InvalidDataException("The update tried to leave the game directory.");

            return fullPath;
        }

        // Same names as the standalone patchers use, so they share originals
        private static string BackupPathFor(string fullPath)
        {
            return fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? fullPath[..^4] + ".original.exe"
                : fullPath + ".original";
        }

        private bool IsGameRunning()
        {
            string executable = Resolve(ExecutableRelativePath);
            foreach (Process process in Process.GetProcessesByName("MarvelHeroesOmega"))
            {
                try
                {
                    // A second install elsewhere does not block this one
                    if (string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch
                {
                    return true;
                }
            }

            return false;
        }

        private static string Hash(byte[] data)
        {
            return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        }

        private static string HashFile(string path)
        {
            if (File.Exists(path) == false)
                return string.Empty;

            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        // The state belongs to the game install, not to one copy of the launcher
        private PatchState LoadState()
        {
            string path = Path.Combine(_gameDirectory, StateFileName);
            if (File.Exists(path) == false)
                return new();

            return JsonSerializer.Deserialize(File.ReadAllBytes(path), JsonContext.Default.PatchState) ?? new();
        }

        private void SaveState(PatchState state)
        {
            string path = Path.Combine(_gameDirectory, StateFileName);
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(state, JsonContext.Default.PatchState));
            File.Move(path + ".tmp", path, true);
        }
    }
}
