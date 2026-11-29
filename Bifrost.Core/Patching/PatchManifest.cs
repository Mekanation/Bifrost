namespace Bifrost.Core.Patching
{
    /// <summary>
    /// A signed list of the game files a server wants, and how to build them from the player's originals.
    /// </summary>
    public class PatchManifest
    {
        public const int CurrentFormat = 1;

        public int Format { get; set; }
        public long Release { get; set; }                   // only ever goes up
        public string GamePackageSha256 { get; set; }       // UnrealEngine3/MarvelGame/CookedPCConsole/MarvelGame.upk
        public PatchExecutable Executable { get; set; }
        public List<PatchFile> DataFiles { get; set; } = new();
    }

    public class PatchExecutable
    {
        public string OriginalSha256 { get; set; }
        public Dictionary<string, PatchVariant> Variants { get; set; } = new();     // ui, ui_drag, ui_loot, ui_drag_loot
        public List<string> OlderSha256 { get; set; } = new();
    }

    public class PatchVariant
    {
        public string Sha256 { get; set; }
        public string Delta { get; set; }
        public string DeltaSha256 { get; set; }
    }

    public class PatchFile
    {
        public string Path { get; set; }                    // relative to the game directory, under Data/Game/
        public string Type { get; set; }                    // "plain" or "pak"
        public string OriginalSha256 { get; set; }
        public string Sha256 { get; set; }
        public string Delta { get; set; }
        public string DeltaSha256 { get; set; }
        public List<string> OlderSha256 { get; set; } = new();
    }

    /// <summary>
    /// What the launcher changed, so it can be undone without the server.
    /// </summary>
    public class PatchState
    {
        public string PatchUrl { get; set; } = string.Empty;
        public Dictionary<string, long> LatestRelease { get; set; } = new();        // by patch URL
        public Dictionary<string, PatchedFileState> Files { get; set; } = new();    // by relative path
    }

    public class PatchedFileState
    {
        public string OriginalSha256 { get; set; }
        public List<string> PatchedSha256 { get; set; } = new();
    }
}
