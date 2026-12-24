using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

internal sealed class CargoTestSandbox : IDisposable
{
    internal string Root { get; } = Path.Join(Path.GetTempPath(), "UniGetUI-CargoTests", Guid.NewGuid().ToString("N"));

    internal CargoTestSandbox() => Directory.CreateDirectory(Root);

    internal string PathFor(string name) => Path.Join(Root, name.Replace('/', Path.DirectorySeparatorChar));

    internal void Write(string name, byte[] bytes)
    {
        string path = PathFor(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    internal void WriteText(string name, string text) => Write(name, Encoding.UTF8.GetBytes(text));

    internal IDisposable IsolateEnvironment() => new CargoTestEnvironment(
        ("CARGO_HOME", PathFor("home")), ("CARGO_INSTALL_ROOT", null), ("CARGO_BUILD_TARGET", null),
        ("RUSTFLAGS", null), ("CARGO_BUILD_RUSTFLAGS", null), ("CARGO_ENCODED_RUSTFLAGS", null));

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

internal sealed class CargoTestEnvironment : IDisposable
{
    private readonly (string Name, string? Value)[] _previous;

    internal CargoTestEnvironment(params (string Name, string? Value)[] variables)
    {
        _previous = variables.Select(v => (v.Name, Environment.GetEnvironmentVariable(v.Name))).ToArray();
        foreach (var (name, value) in variables)
            Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous)
            Environment.SetEnvironmentVariable(name, value);
    }
}

internal sealed class CargoTestHttpFixture : IDisposable
{
    private readonly Func<HttpMessageHandler>? _previous = CargoHttp.TestHandlerFactory;
    internal Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = new(StringComparer.Ordinal);
    internal List<Uri> Requests { get; } = [];

    internal CargoTestHttpFixture() => CargoHttp.TestHandlerFactory = () => new Handler(this);

    internal void Bytes(string url, byte[] bytes) =>
        Routes[url] = () => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    internal void Text(string url, string text) => Bytes(url, Encoding.UTF8.GetBytes(text));

    internal void Status(string url, HttpStatusCode status) => Routes[url] = () => new(status);

    internal void Redirect(string url, string location)
    {
        Routes[url] = () =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return response;
        };
    }

    public void Dispose() => CargoHttp.TestHandlerFactory = _previous;

    private sealed class Handler(CargoTestHttpFixture fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Uri uri = request.RequestUri!;
            Assert.Equal("https", uri.Scheme);
            Assert.Equal(HttpMethod.Get, request.Method);
            fixture.Requests.Add(uri);
            if (!fixture.Routes.TryGetValue(uri.AbsoluteUri, out var respond))
                throw new InvalidOperationException("Unexpected fake Cargo request: " + uri);
            return Task.FromResult(respond());
        }
    }
}

/// <summary>
/// A local crates.io that answers as the real one does from 2027-02-01: the crate endpoint never
/// lists versions, and returns keywords and categories only when 'include' asks for them.
/// </summary>
internal sealed class CargoTestRegistry : IDisposable
{
    private readonly TestHttpServer _server;
    // Unique per registry: cached index entries outlive a test, and a port can be reused.
    private readonly string _etag = $"\"{Guid.NewGuid():N}\"";
    private readonly Dictionary<string, (int Status, string Body)> _routes = new(StringComparer.Ordinal);

    internal CargoTestRegistry()
    {
        _server = new(request =>
        {
            RevalidationTags.Add(request.Headers["If-None-Match"]);
            if (request.Headers["If-None-Match"] == _etag)
                return (304, "", "text/plain");
            var (status, body) = _routes.GetValueOrDefault(request.RawUrl!, (404, "{}"));
            return (status, body, "application/json");
        }, responseHeaders: new Dictionary<string, string> { ["ETag"] = _etag });
        CratesIOClient.InvalidateCache();
        CratesIOClient.TEST_ApiUrlOverride = BaseUrl + "/api/v1";
        CratesIOClient.TEST_IndexUrlOverride = BaseUrl + "/index";
    }

    internal string BaseUrl => _server.BaseUri.AbsoluteUri.TrimEnd('/');
    internal string ETag => _etag;
    internal IReadOnlyList<string> RequestPaths => _server.RequestPaths;
    internal List<string?> RevalidationTags { get; } = [];

    internal static string CratePath(string id) => $"/api/v1/crates/{id}?include=keywords,categories";
    internal static string VersionPath(string id, string version) => $"/api/v1/crates/{id}/{version}";
    internal static string IndexPath(string id) => $"/index/{id[..2]}/{id[2..4]}/{id}";

    internal static string IndexLine(string version, bool yanked = false, string pubtime = "2026-09-01T12:00:00Z") =>
        $$"""{"name":"fixture","vers":"{{version}}","deps":[],"cksum":"00","features":{},"yanked":{{(yanked ? "true" : "false")}},"pubtime":"{{pubtime}}"}""";

    internal void Respond(string path, int status, string body) => _routes[path] = (status, body);

    internal void Index(string id, params string[] lines) =>
        Respond(IndexPath(id), 200, string.Concat(lines.Select(line => line + "\n")));

    internal void Crate(string id, string? maxStable, string newest, string details = "",
        string keywords = "[]", string categories = "[]")
    {
        string Body(string keywordsJson, string categoriesJson) => $$"""
            {"crate":{"name":"{{id}}",{{details}}"max_stable_version":{{(maxStable is null ? "null" : $"\"{maxStable}\"")}},
              "max_version":"{{newest}}","newest_version":"{{newest}}","versions":null,"keywords":{{keywordsJson}},"categories":null},
             "versions":null,"keywords":null,"categories":{{categoriesJson}}}
            """;
        Respond($"/api/v1/crates/{id}", 200, Body("null", "null"));
        Respond(CratePath(id), 200, Body(keywords, categories));
    }

    internal void Version(string id, string version, string checksum = "abc", string details = "") =>
        Respond(VersionPath(id, version), 200, $$"""
            {"version":{"num":"{{version}}","checksum":"{{checksum}}",{{details}}
              "dl_path":"/api/v1/crates/{{id}}/{{version}}/download","yanked":false}
            }
            """);

    public void Dispose()
    {
        CratesIOClient.TEST_ApiUrlOverride = null;
        CratesIOClient.TEST_IndexUrlOverride = null;
        CratesIOClient.InvalidateCache();
        _server.Dispose();
    }
}

internal static class CargoTestData
{
    internal const string Id = "fixture-tool";
    internal const string Version = "1.2.3";
    internal const string Target = "x86_64-pc-windows-msvc";
    internal const string SourceUrl = "https://crates.io/api/v1/crates/fixture-tool/1.2.3/download";
    internal const string BinaryUrl = "https://publisher.test/fixture-tool/1.2.3/fixture.zip";

    internal static string Hash(byte[] bytes) => "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static readonly byte[] SigningSeed = Convert.FromHexString(
        "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
    internal static readonly byte[] SigningKeyId = [1, 2, 3, 4, 5, 6, 7, 8];

    internal static byte[] Ed25519Sign(byte[] seed, byte[] message)
    {
        byte[] hash = SHA512.HashData(seed);
        BigInteger secret = new(Clamp(hash), isUnsigned: true);
        byte[] publicKey = CargoMinisign.Ed25519.MultiplyBase(secret);
        BigInteger r = CargoMinisign.Ed25519.Scalar([.. hash.AsSpan(32), .. message]);
        byte[] encodedR = CargoMinisign.Ed25519.MultiplyBase(r);
        BigInteger k = CargoMinisign.Ed25519.Scalar([.. encodedR, .. publicKey, .. message]);
        byte[] s = new byte[32];
        ((r + k * secret) % CargoMinisign.Ed25519.L).TryWriteBytes(s, out _, isUnsigned: true);
        return [.. encodedR, .. s];
    }

    internal static byte[] Ed25519PublicKey(byte[] seed) => CargoMinisign.Ed25519.MultiplyBase(
        new BigInteger(Clamp(SHA512.HashData(seed)), isUnsigned: true));

    internal static string MinisignPublicKey(byte[]? keyId = null) => Convert.ToBase64String(
        [(byte)'E', (byte)'d', .. keyId ?? SigningKeyId, .. Ed25519PublicKey(SigningSeed)]);

    internal static string MinisignSignature(byte[] content, string trustedComment = "timestamp:1",
        byte[]? keyId = null, bool prehashed = true)
    {
        byte[] signature = Ed25519Sign(SigningSeed,
            prehashed ? CargoMinisign.Blake2b512(content) : content);
        byte[] global = Ed25519Sign(SigningSeed, [.. signature, .. Encoding.UTF8.GetBytes(trustedComment)]);
        return "untrusted comment: test\n"
            + Convert.ToBase64String([(byte)'E', (byte)(prehashed ? 'D' : 'd'), .. keyId ?? SigningKeyId, .. signature])
            + "\ntrusted comment: " + trustedComment + "\n" + Convert.ToBase64String(global) + "\n";
    }

    private static byte[] Clamp(byte[] hash)
    {
        byte[] secret = hash[..32];
        secret[0] &= 248;
        secret[31] = (byte)((secret[31] & 127) | 64);
        return secret;
    }

    internal static CargoBinaryPlan Plan(string version = Version, string target = Target,
        string[]? binaries = null, string format = "zip", string? binaryPath = null) =>
        new(Id, version, target, binaries ?? ["tool"], new Uri(BinaryUrl), format, Hash([]), binaryPath);

    internal static CargoIndexVersion IndexVersion(string version, bool yanked = false) =>
        new() { vers = version, yanked = yanked };

    internal static CargoManifestVersion VersionInfo(string version = Version, string checksum = "",
        string[]? binaries = null) => new()
        {
            num = version,
            checksum = checksum,
            dl_path = "/source-download",
            bin_names = binaries ?? ["tool"],
        };

    internal static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in entries)
            {
                using Stream stream = zip.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        return output.ToArray();
    }

    internal static byte[] Tar(bool gzip, params (string Name, byte[] Bytes)[] entries)
    {
        using var output = new MemoryStream();
        using (var tar = new TarWriter(output, leaveOpen: true))
            foreach (var (name, bytes) in entries)
            {
                using var content = new MemoryStream(bytes);
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = content });
            }
        if (!gzip)
            return output.ToArray();
        using var compressed = new MemoryStream();
        using (var zip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zip.Write(output.ToArray());
        return compressed.ToArray();
    }

    // Minimal inert headers: these payloads are validated/staged, never launched.
    internal static byte[] Executable(string target = Target)
    {
        byte[] bytes = new byte[128];
        bool arm = target.StartsWith("aarch64-", StringComparison.Ordinal);
        if (target.Contains("-windows-", StringComparison.Ordinal))
        {
            bytes[0] = (byte)'M';
            bytes[1] = (byte)'Z';
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), 64);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64), 0x4550);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(68), (ushort)(arm ? 0xAA64 : 0x8664));
        }
        else if (target.Contains("-linux-", StringComparison.Ordinal))
        {
            bytes[0] = 0x7F;
            bytes[1] = (byte)'E';
            bytes[2] = (byte)'L';
            bytes[3] = (byte)'F';
            bytes[4] = 2;
            bytes[5] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), (ushort)(arm ? 183 : 62));
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0xFEEDFACF);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), arm ? 0x100000CU : 0x1000007U);
        }
        return bytes;
    }
}
