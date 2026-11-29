using System.Security.Cryptography;
using System.Text.Json;
using Bifrost.Core.Patching;
using Bifrost.Core.Serialization;

// Admin tool: creates the signing key and turns patch data into a signed release for a web server.

const string GamePackageSha256 = "d9c98071ecbbf5d2b35936fa52283b804c45acccaa16faf232561c796ee9cdc6";     // 2.16a MarvelGame.upk
const string PrivateKeyFile = "patch-private-key.pem";
const string PublicKeyFile = "PatchPublicKey.pem";

try
{
    switch (args.FirstOrDefault())
    {
        case "keygen" when args.Length == 2:
            return KeyGen(args[1]);

        case "package" when args.Length is 4 or 5:
            return Package(args[1], args[2], args[3], args.Length == 5 ? long.Parse(args[4]) : long.Parse(DateTime.UtcNow.ToString("yyyyMMddHHmm")));

        case "apply" when args.Length >= 4:                 // for testing a release against a copy of the game
            return Apply(args[1], args[2], args[3], args[4..]);

        case "restore" when args.Length == 2:
            return Report(new GamePatcher(args[1], string.Empty).Restore());

        default:
            Console.WriteLine("""
                Bifrost patch tool

                  keygen  <key folder>
                          Creates your signing key. Do this once. Keep the private key secret and backed up.

                  package <patchdata folder> <release folder> <private key file> [release number]
                          Builds a signed release. Upload everything in the release folder to your website.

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

static int Package(string input, string output, string privateKeyPath, long release)
{
    using JsonDocument source = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(input, "manifest.json")));
    JsonElement exe = source.RootElement.GetProperty("exe");

    PatchManifest manifest = new()
    {
        Format = PatchManifest.CurrentFormat,
        Release = release,
        GamePackageSha256 = GamePackageSha256,
        Executable = new()
        {
            OriginalSha256 = exe.GetProperty("original").GetString(),
            OlderSha256 = [.. exe.GetProperty("older").EnumerateArray().Select(v => v.GetString())],
        },
    };

    Directory.CreateDirectory(output);

    string CopyDelta(string name)
    {
        if (name != Path.GetFileName(name))
            throw new InvalidDataException($"Bad delta name: {name}");

        byte[] delta = File.ReadAllBytes(Path.Combine(input, name));
        File.WriteAllBytes(Path.Combine(output, name), delta);
        return Convert.ToHexString(SHA256.HashData(delta)).ToLowerInvariant();
    }

    foreach (JsonProperty variant in exe.GetProperty("variants").EnumerateObject())
    {
        string name = variant.Name + ".delta";
        manifest.Executable.Variants[variant.Name] = new() { Sha256 = variant.Value.GetString(), Delta = name, DeltaSha256 = CopyDelta(name) };
    }

    foreach (JsonElement file in source.RootElement.GetProperty("files").EnumerateArray())
    {
        string name = file.GetProperty("delta").GetString();
        manifest.DataFiles.Add(new()
        {
            Path = file.GetProperty("path").GetString().Replace('\\', '/'),
            Type = file.GetProperty("type").GetString(),
            OriginalSha256 = file.GetProperty("original").GetString(),
            Sha256 = file.GetProperty("patched").GetString(),
            Delta = name,
            DeltaSha256 = CopyDelta(name),
            OlderSha256 = [.. file.GetProperty("older").EnumerateArray().Select(v => v.GetString())],
        });
    }

    byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonContext.Default.PatchManifest);

    using ECDsa key = ECDsa.Create();
    key.ImportFromPem(File.ReadAllText(privateKeyPath));

    File.WriteAllBytes(Path.Combine(output, "manifest.json"), manifestBytes);
    File.WriteAllBytes(Path.Combine(output, "manifest.sig"), key.SignData(manifestBytes, HashAlgorithmName.SHA256));

    Console.WriteLine($"Release {release} written to {output}");
    return 0;
}

static int Apply(string releaseFolder, string gameFolder, string publicKeyPath, string[] flags)
{
    PatchOptions options = new()
    {
        UiScale = flags.Contains("ui"),
        MovablePanels = flags.Contains("drag"),
        LootFilter = flags.Contains("loot"),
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
