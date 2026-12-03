using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Foundation.Config;
using Xunit;

namespace Foundation.Tests;

public class AesSecretProtectorTests
{
    private readonly AesSecretProtector _protector = AesSecretProtector.FromBase64(AesSecretProtector.GenerateKey());

    [Fact]
    public void Round_trips_and_marks_value()
    {
        var encrypted = _protector.Protect("סיסמה-Secret!");
        Assert.True(SecretFormat.IsProtected(encrypted));
        Assert.DoesNotContain("Secret", encrypted);
        Assert.Equal("סיסמה-Secret!", _protector.Unprotect(encrypted));
    }

    [Fact]
    public void Same_text_encrypts_differently_each_time() =>
        Assert.NotEqual(_protector.Protect("x"), _protector.Protect("x"));

    [Fact]
    public void Tampered_value_is_rejected()
    {
        var encrypted = _protector.Protect("secret");
        var bytes = Convert.FromBase64String(encrypted.Substring(4));
        bytes[20] ^= 1;
        Assert.Throws<CryptographicException>(() => _protector.Unprotect("enc:" + Convert.ToBase64String(bytes)));
    }

    [Fact]
    public void Other_key_cannot_decrypt()
    {
        var other = AesSecretProtector.FromBase64(AesSecretProtector.GenerateKey());
        Assert.Throws<CryptographicException>(() => other.Unprotect(_protector.Protect("secret")));
    }

    [Fact]
    public void Plain_value_passes_through_unprotect() => Assert.Equal("plain", _protector.Unprotect("plain"));
}

public class LocalConfigTests
{
    public sealed class AppConfig
    {
        public DbSection Database { get; set; } = new();
        public List<FtpSection> Ftp { get; set; } = new();
        public Dictionary<string, FtpSection> Named { get; set; } = new();
        public string? LogFolder { get; set; }
    }

    public sealed class DbSection
    {
        public string Server { get; set; } = "";
        [Encrypt] public string? Password { get; set; }
    }

    public sealed class FtpSection
    {
        public string Host { get; set; } = "";
        [Encrypt] public string? Password { get; set; }
    }

    [Fact]
    public void Encrypts_plain_secrets_in_file_and_returns_them_decrypted()
    {
        var protector = AesSecretProtector.FromBase64(AesSecretProtector.GenerateKey());
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        File.WriteAllText(path, """
        {
          // comments are allowed
          "database": { "server": "srv", "password": "p1" },
          "ftp": [ { "host": "h1", "password": "p2" } ],
          "named": { "bank": { "host": "h2", "password": "p3" } },
          "logFolder": "logs",
        }
        """);
        try
        {
            var config = LocalConfig.Load<AppConfig>(path, protector);
            Assert.Equal("p1", config.Database.Password);
            Assert.Equal("p2", config.Ftp[0].Password);
            Assert.Equal("p3", config.Named["bank"].Password);
            Assert.Equal("logs", config.LogFolder);

            var text = File.ReadAllText(path);
            Assert.DoesNotContain("\"p1\"", text);
            Assert.DoesNotContain("\"p2\"", text);
            Assert.DoesNotContain("\"p3\"", text);
            Assert.Contains("enc:", text);

            // Second load: nothing to encrypt, file unchanged, same values.
            var before = File.ReadAllText(path);
            var again = LocalConfig.Load<AppConfig>(path, protector);
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal("p1", again.Database.Password);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class JsonMergeTests
{
    [Fact]
    public void Upper_layer_overrides_only_what_it_states()
    {
        var lower = JsonNode.Parse("""{ "a": 1, "log": { "level": "All", "mailTo": "it@x" }, "list": [1,2] }""")!.AsObject();
        var upper = JsonNode.Parse("""{ "Log": { "MailTo": "fin@x" }, "list": [3], "b": null }""")!.AsObject();

        var merged = JsonMerge.Merge(lower, upper);

        Assert.Equal(1, merged["a"]!.GetValue<int>());
        Assert.Equal("All", merged["log"]!["level"]!.GetValue<string>());
        Assert.Equal("fin@x", merged["log"]!["MailTo"]!.GetValue<string>());
        Assert.Single(merged["list"]!.AsArray());
        Assert.False(merged.ContainsKey("b"));
        Assert.Equal("it@x", lower["log"]!["mailTo"]!.GetValue<string>()); // inputs untouched
    }
}

public class SettingsStoreTests
{
    public sealed class ImportSettings
    {
        public string? Path { get; set; }
        public bool CheckDuplicateFile { get; set; }
        public LogPart Log { get; set; } = new();
        [Encrypt] public string? ApiPassword { get; set; }
    }

    public sealed class LogPart
    {
        public string? MailTo { get; set; }
        public string Level { get; set; } = "All";
    }

    private sealed class MemorySource : ISettingsSource
    {
        public List<SettingsRow> Rows { get; } = new();
        public string Version { get; set; } = "1";
        public int Loads { get; private set; }

        public Task<IReadOnlyList<SettingsRow>> LoadAsync(CancellationToken ct)
        {
            Loads++;
            return Task.FromResult<IReadOnlyList<SettingsRow>>(Rows.ToList());
        }

        public Task<string> GetVersionAsync(CancellationToken ct) => Task.FromResult(Version);
    }

    private static readonly AesSecretProtector Protector = AesSecretProtector.FromBase64(AesSecretProtector.GenerateKey());

    private static MemorySource Source() => new()
    {
        Rows =
        {
            new SettingsRow { Type = "Global", Code = "default", Settings = """{ "log": { "mailTo": "it@x", "level": "All" } }""" },
            new SettingsRow { Type = "Imp", Code = "imp.BankLeumi", Settings = $$"""{ "path": "\\\\srv\\in", "log": { "mailTo": "finance@x" }, "apiPassword": "{{Protector.Protect("s3cret")}}" }""" },
            new SettingsRow { Type = "Run", Code = "run.Daily", Settings = """{ "log": { "mailTo": "ops@x" }, "steps": [] }""" },
        }
    };

    [Fact]
    public async Task Standalone_code_overrides_global()
    {
        var store = new SettingsStore(Source(), Protector);
        var s = await store.ResolveAsync<ImportSettings>(SettingsLayer.Row("Global", "default"), SettingsLayer.Row("Imp", "imp.BankLeumi"));
        Assert.Equal("finance@x", s.Log.MailTo);
        Assert.Equal("All", s.Log.Level);
        Assert.Equal(@"\\srv\in", s.Path);
        Assert.Equal("s3cret", s.ApiPassword);
    }

    [Fact]
    public async Task Inside_a_run_the_run_and_step_override_the_code()
    {
        var store = new SettingsStore(Source(), Protector);
        var runLayer = (await store.GetRawAsync("Run", "run.Daily"))!;
        runLayer.Remove("steps");
        var step = JsonNode.Parse("""{ "checkDuplicateFile": true }""")!.AsObject();

        var s = await store.ResolveAsync<ImportSettings>(
            SettingsLayer.Row("Global", "default"),
            SettingsLayer.Row("Imp", "imp.BankLeumi"),
            SettingsLayer.Inline(runLayer, "run.Daily"),
            SettingsLayer.Inline(step, "run.Daily step 1"));

        Assert.Equal("ops@x", s.Log.MailTo);
        Assert.True(s.CheckDuplicateFile);
        Assert.Equal(@"\\srv\in", s.Path);
    }

    [Fact]
    public async Task Unknown_field_is_reported_with_the_chain()
    {
        var source = Source();
        source.Rows.Add(new SettingsRow { Type = "Imp", Code = "imp.Typo", Settings = """{ "pathh": "x" }""" });
        var store = new SettingsStore(source, Protector);
        var ex = await Assert.ThrowsAsync<SettingsException>(() => store.ResolveAsync<ImportSettings>(SettingsLayer.Row("Imp", "imp.Typo")));
        Assert.Contains("Imp/imp.Typo", ex.Message);
    }

    [Fact]
    public async Task Missing_required_row_throws_and_optional_is_skipped()
    {
        var store = new SettingsStore(Source(), Protector);
        await Assert.ThrowsAsync<SettingsException>(() => store.ResolveAsync<ImportSettings>(SettingsLayer.Row("Imp", "imp.None")));
        var s = await store.ResolveAsync<ImportSettings>(SettingsLayer.Row("Global", "default"), SettingsLayer.Row("Imp", "imp.None", required: false));
        Assert.Equal("it@x", s.Log.MailTo);
    }

    [Fact]
    public async Task Reloads_only_when_version_changes()
    {
        var source = Source();
        var store = new SettingsStore(source, Protector, TimeSpan.Zero);
        await store.GetCodesAsync("Imp");
        await store.GetCodesAsync("Imp");
        Assert.Equal(1, source.Loads);

        source.Rows.Add(new SettingsRow { Type = "Imp", Code = "imp.New", Settings = "{}" });
        source.Version = "2";
        var codes = await store.GetCodesAsync("Imp");
        Assert.Equal(2, source.Loads);
        Assert.Contains("imp.New", codes);
    }

    [Fact]
    public void ProtectForSave_encrypts_plain_secret_only()
    {
        var store = new SettingsStore(Source(), Protector);
        var saved = store.ProtectForSave<ImportSettings>("""{ "apiPassword": "plain", "path": "p" }""");
        var node = JsonNode.Parse(saved)!;
        Assert.StartsWith("enc:", node["apiPassword"]!.GetValue<string>());
        Assert.Equal("p", node["path"]!.GetValue<string>());
    }
}
