using System.Security.Cryptography;
using System.Text.Json;
using Bifrost.Core.Patching;
using Bifrost.Core.Serialization;

// Admin tool: creates the signing key, turns .sip edits into a signed patch, and builds signed releases for a web server.

const string GamePackageSha256 = "d9c98071ecbbf5d2b35936fa52283b804c45acccaa16faf232561c796ee9cdc6";     // 2.16a MarvelGame.upk
const string PrivateKeyFile = "patch-private-key.pem";
const string PublicKeyFile = "PatchPublicKey.pem";
const string SipInfoSuffix = ".sipinfo.json";

try
{
    string command = args.FirstOrDefault();
    List<string> positional = new();
    Dictionary<string, List<string>> options = new(StringComparer.OrdinalIgnoreCase);

    for (int i = 1; i < args.Length; i++)
    {
        if (args[i].StartsWith("--"))
        {
            if (i + 1 >= args.Length)
                throw new InvalidDataException($"{args[i]} needs a value.");

            if (options.TryGetValue(args[i], out List<string> values) == false)
                options[args[i]] = values = new();

            values.Add(args[++i]);
        }
        else
        {
            positional.Add(args[i]);
        }
    }

    string Option(string name) => options.TryGetValue(name, out List<string> values) ? values[^1] : null;
    long ReleaseNumber() => Option("--release") != null ? long.Parse(Option("--release")) : long.Parse(DateTime.UtcNow.ToString("yyyyMMddHHmm"));

    switch (command)
    {
        case "keygen" when positional.Count == 1:
            return KeyGen(positional[0]);

        case "sipdiff" when positional.Count == 3:
            return SipDiff(positional[0], positional[1], positional[2], Option("--key"), Option("--path"), ReleaseNumber());

        case "package" when positional.Count is 3 or 4:
            return Package(positional[0], positional[1], positional[2],
                positional.Count == 4 ? long.Parse(positional[3]) : ReleaseNumber(),
                options.TryGetValue("--sip", out List<string> sipFolders) ? sipFolders : new List<string>());

        case "apply" when positional.Count >= 3:            // for testing a release against a copy of the game
            return Apply(positional[0], positional[1], positional[2], positional.Skip(3));

        case "restore" when positional.Count == 1:
            return Report(new GamePatcher(positional[0], string.Empty).Restore());

        case "sipsame" when positional.Count == 2:          // for tests: do two .sip files hold the same contents?
            bool same = SipPatch.SameContent(File.ReadAllBytes(positional[0]), File.ReadAllBytes(positional[1]));
            Console.WriteLine(same ? "SAME" : "DIFFERENT");
            return same ? 0 : 1;

        case "sipmake-test" when positional.Count == 2:     // for tests: makes a changed copy of a .sip
            File.WriteAllBytes(positional[1], SipPatch.MakeTestArchive(File.ReadAllBytes(positional[0])));
            return 0;

        default:
            Console.WriteLine("""
                Bifrost patch tool

                  keygen  <key folder>
                          Creates your signing key. Do this once. Keep the private key secret and backed up.

                  sipdiff <unmodified .sip> <modified .sip> <output folder> [--key <private key file>] [--path <game path>] [--release <number>]
                          Compares the unmodified file with the one you edited (for example in OpenCalligraphy) and writes a small patch.
                          With --key it also signs it, so the output folder is a complete release to upload.
                          --path is where the file lives in the game folder. The default is Data/Game/<file name>.

                  package <patchdata folder or -> <release folder> <private key file> [release number] [--sip <sipdiff folder>]...
                          Builds a signed release. Upload everything in the release folder to your website.
                          Use - instead of a patchdata folder for a release that only has .sip patches.

                  apply   <release folder or https address> <game folder> <public key file> [ui] [drag] [loot]
                  restore <game folder>
                          For testing on a copy of the game.
                """);
            return 2;
    }
}
catch (Exception e)
{
    Console.WriteLine($"Error: {e.Message}");
    return 1;
}

static int KeyGen(string folder)
{
    Directory.CreateDirectory(folder);
    string privatePath = Path.Combine(folder, PrivateKeyFile);
    string publicPath = Path.Combine(folder, PublicKeyFile);

    // Overwriting a key would strand every launcher built with the old one
    if (File.Exists(privatePath) || File.Exists(publicPath))
    {
        Console.WriteLine("A key already exists in that folder. Nothing was changed.");
        return 1;
    }

    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    File.WriteAllText(privatePath, key.ExportPkcs8PrivateKeyPem());
    File.WriteAllText(publicPath, key.ExportSubjectPublicKeyInfoPem());

    Console.WriteLine($"Private key: {privatePath}");
    Console.WriteLine("  Keep it secret and back it up. Anyone who has it can change your players' game files.");
    Console.WriteLine($"Public key:  {publicPath}");
    Console.WriteLine("  Copy it over Bifrost.Core\\Data\\PatchPublicKey.pem and build the launcher.");
    return 0;
}

static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

static int SipDiff(string unmodifiedPath, string modifiedPath, string output, string privateKeyPath, string gamePath, long release)
{
    string fileName = Path.GetFileName(unmodifiedPath);
    gamePath = (gamePath ?? "Data/Game/" + fileName).Replace('\\', '/');
    if (gamePath.StartsWith("Data/Game/", StringComparison.OrdinalIgnoreCase) == false || gamePath.Contains("..") || gamePath.EndsWith(".sip", StringComparison.OrdinalIgnoreCase) == false)
        throw new InvalidDataException("--path must be a .sip file under Data/Game/, for example Data/Game/Calligraphy.sip");

    if (string.Equals(Path.GetFullPath(unmodifiedPath), Path.GetFullPath(modifiedPath), StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("The unmodified and modified files are the same file. Give it the original first, then your edited copy.");

    byte[] original = File.ReadAllBytes(unmodifiedPath);
    byte[] modified = File.ReadAllBytes(modifiedPath);

    (byte[] patch, int changed, int added, int removed) = SipPatch.Create(original, modified);
    if (changed + added + removed == 0)
        throw new InvalidDataException("The two files have the same contents. There is nothing to patch.");

    // The same code players run: if this matches, the launcher will produce the same result
    byte[] result = SipPatch.Apply(original, patch);
    if (SipPatch.SameContent(result, modified) == false)
        throw new InvalidDataException("Internal check failed: the patch does not rebuild your edited file. Nothing was written.");

    Directory.CreateDirectory(output);
    string deltaName = fileName + ".sipdelta";
    File.WriteAllBytes(Path.Combine(output, deltaName), patch);

    using (FileStream stream = File.Create(Path.Combine(output, fileName + SipInfoSuffix)))
    using (Utf8JsonWriter json = new(stream, new() { Indented = true }))
    {
        json.WriteStartObject();
        json.WriteString("path", gamePath);
        json.WriteString("type", "sip");
        json.WriteString("original", Sha256(original));
        json.WriteString("patched", Sha256(result));
        json.WriteString("delta", deltaName);
        json.WriteEndObject();
    }

    Console.WriteLine($"{fileName}: {changed} entries changed, {added} added, {removed} removed.");
    Console.WriteLine($"Patch file: {Path.Combine(output, deltaName)} ({patch.Length:N0} bytes)");
    Console.WriteLine("Checked: applying it to the unmodified file gives the same contents as your edited file.");

    if (privateKeyPath != null)
        return Package("-", output, privateKeyPath, release, new List<string> { output });

    Console.WriteLine("Not signed yet. Add --key <private key file> to make a release, or use 'package ... --sip' to combine it with other patches.");
    return 0;
}

static int Package(string input, string output, string privateKeyPath, long release, List<string> sipFolders)
{
    PatchManifest manifest = new()
    {
        Format = PatchManifest.CurrentFormat,
        Release = release,
        GamePackageSha256 = GamePackageSha256,
    };

    Directory.CreateDirectory(output);

    string CopyDelta(string inputFolder, string name)
    {
        if (name != Path.GetFileName(name))
            throw new InvalidDataException($"Bad delta name: {name}");

        byte[] delta = File.ReadAllBytes(Path.Combine(inputFolder, name));
        File.WriteAllBytes(Path.Combine(output, name), delta);
        return Sha256(delta);
    }

    if (input != "-")
    {
        using JsonDocument source = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(input, "manifest.json")));
        JsonElement exe = source.RootElement.GetProperty("exe");

        manifest.Executable = new()
        {
            OriginalSha256 = exe.GetProperty("original").GetString(),
            OlderSha256 = [.. exe.GetProperty("older").EnumerateArray().Select(v => v.GetString())],
        };

        foreach (JsonProperty variant in exe.GetProperty("variants").EnumerateObject())
        {
            string name = variant.Name + ".delta";
            manifest.Executable.Variants[variant.Name] = new() { Sha256 = variant.Value.GetString(), Delta = name, DeltaSha256 = CopyDelta(input, name) };
        }

        // Data files are optional: the master patch no longer has any
        List<JsonElement> dataFileList = source.RootElement.TryGetProperty("files", out JsonElement dataFiles) ? new List<JsonElement>(dataFiles.EnumerateArray()) : new List<JsonElement>();
        foreach (JsonElement file in dataFileList)
        {
            string name = file.GetProperty("delta").GetString();
            manifest.DataFiles.Add(new()
            {
                Path = file.GetProperty("path").GetString().Replace('\\', '/'),
                Type = file.GetProperty("type").GetString(),
                OriginalSha256 = file.GetProperty("original").GetString(),
                Sha256 = file.GetProperty("patched").GetString(),
                Delta = name,
                DeltaSha256 = CopyDelta(input, name),
                OlderSha256 = [.. file.GetProperty("older").EnumerateArray().Select(v => v.GetString())],
            });
        }
    }

    // .sip patches made with sipdiff
    foreach (string folder in sipFolders)
    {
        string[] infos = Directory.GetFiles(folder, "*" + SipInfoSuffix);
        if (infos.Length == 0)
            throw new InvalidDataException($"No .sip patch found in {folder}. Run sipdiff first.");

        foreach (string infoPath in infos)
        {
            using JsonDocument info = JsonDocument.Parse(File.ReadAllBytes(infoPath));
            JsonElement root = info.RootElement;
            string path = root.GetProperty("path").GetString().Replace('\\', '/');
            string name = root.GetProperty("delta").GetString();

            if (manifest.DataFiles.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"{path} is already patched by another part of this release.");

            manifest.DataFiles.Add(new()
            {
                Path = path,
                Type = "sip",
                OriginalSha256 = root.GetProperty("original").GetString(),
                Sha256 = root.GetProperty("patched").GetString(),
                Delta = name,
                DeltaSha256 = CopyDelta(folder, name),
            });
        }
    }

    if (manifest.Executable == null && manifest.DataFiles.Count == 0)
        throw new InvalidDataException("There is nothing in this release.");

    byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonContext.Default.PatchManifest);

    using ECDsa key = ECDsa.Create();
    key.ImportFromPem(File.ReadAllText(privateKeyPath));

    File.WriteAllBytes(Path.Combine(output, "manifest.json"), manifestBytes);
    File.WriteAllBytes(Path.Combine(output, "manifest.sig"), key.SignData(manifestBytes, HashAlgorithmName.SHA256));

    Console.WriteLine($"Release {release} written to {output}");
    Console.WriteLine("Upload everything in that folder to your patch address. Never upload the private key.");
    return 0;
}

static int Apply(string releaseFolder, string gameFolder, string publicKeyPath, IEnumerable<string> flags)
{
    List<string> list = [.. flags];
    PatchOptions options = new()
    {
        UiScale = list.Contains("ui"),
        MovablePanels = list.Contains("drag"),
        LootFilter = list.Contains("loot"),
    };

    GamePatcher patcher = new(gameFolder, File.ReadAllText(publicKeyPath));

    // A web address is downloaded the same way the launcher does it
    if (releaseFolder.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        return Report(patcher.Update(releaseFolder, options));

    string name = "local:" + Path.GetFileName(Path.TrimEndingDirectorySeparator(releaseFolder));
    return Report(patcher.Update(name, options, new FolderSource(releaseFolder)));
}

static int Report(PatchResult result)
{
    Console.WriteLine($"{(result.Success ? "OK" : "FAILED")} changed={result.FilesChanged} {result.Message}");
    return result.Success ? 0 : 1;
}

sealed class FolderSource(string folder) : IPatchSource
{
    public byte[] Get(string fileName, int maxBytes)
    {
        byte[] data = File.ReadAllBytes(Path.Combine(folder, fileName));
        return data.Length <= maxBytes ? data : throw new IOException($"{fileName} is too large.");
    }
}
