using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Foundation.Logging;
using Foundation.Mail;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foundation.Tests;

public class LoggingTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "logtests-" + Guid.NewGuid().ToString("N"));

    private sealed class FakeMail : IMailSender
    {
        public ConcurrentQueue<MailMessageData> Sent { get; } = new();

        public Task SendAsync(MailMessageData message, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(message);
            return Task.CompletedTask;
        }
    }

    private LogSettings Settings(Action<LogSettings>? change = null)
    {
        var s = new LogSettings { Name = "Worker", Folder = _folder, MailTo = "it@x", ErrorMailTo = "errors@x" };
        change?.Invoke(s);
        return s;
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task Error_line_and_error_file_share_the_code()
    {
        using var log = new LogFile(Settings());
        log.Start("Import");
        string code;
        try { throw new InvalidOperationException("boom"); }
        catch (Exception ex) { code = log.Error("Orders", "Order 17 failed", ex); }
        await log.FlushAsync();

        var main = File.ReadAllText(log.CurrentFilePath!);
        var errors = File.ReadAllText(log.CurrentErrorFilePath!);
        Assert.Matches(new Regex(@"^\d{2}-\d{2}-\d{4} \d{2}:\d{2}:\d{2} START", RegexOptions.Multiline), main);
        Assert.Contains($"ERROR   #{code}# Orders => Order 17 failed", main);
        Assert.Contains($"#{code}#", errors);
        Assert.Contains("InvalidOperationException: boom", errors);
        Assert.Matches("^[2-9A-HJ-NP-Z]{6}$", code);
    }

    [Fact]
    public async Task Level_filter_keeps_start_and_summary()
    {
        using var log = new LogFile(Settings(s => s.Level = LogLevelSetting.ErrorsOnly));
        log.Start("s");
        log.Header("h");
        log.Line("l");
        log.Warning("w");
        log.Error("e");
        log.Summary("done");
        await log.FlushAsync();

        var lines = File.ReadAllLines(log.CurrentFilePath!);
        Assert.Equal(new[] { "START", "ERROR", "SUMMARY" }, lines.Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2]).ToArray());
    }

    [Fact]
    public async Task Context_values_are_written_on_every_line()
    {
        using var log = new LogFile(Settings());
        using (LogContext.Push("RunId", 42))
        using (LogContext.Push("Company", "Demo"))
        {
            log.Line("inside");
        }
        log.Line("outside");
        await log.FlushAsync();

        var lines = File.ReadAllLines(log.CurrentFilePath!);
        Assert.Contains("[RunId=42 Company=Demo] inside", lines[0]);
        Assert.DoesNotContain("RunId", lines[1]);
    }

    [Fact]
    public async Task Summary_mail_on_error_only_lists_errors_and_skips_excluded()
    {
        var mail = new FakeMail();
        using var log = new LogFile(Settings(), new LogFileServices { Mail = mail });

        log.Summary("clean run");
        await log.FlushAsync();
        Assert.Empty(mail.Sent);

        var code = log.Error("Orders", "visible");
        log.Error("Orders", "hidden", excludeFromMail: true);
        log.Summary("1 failed");
        await log.FlushAsync();

        var sent = Assert.Single(mail.Sent);
        Assert.Equal("errors@x", sent.To);
        Assert.Equal("Worker - 1 error", sent.Subject);
        Assert.Contains($"#{code}#", sent.Body);
        Assert.DoesNotContain("hidden", sent.Body);
    }

    [Fact]
    public async Task Summary_mail_always_and_subject_placeholders()
    {
        var mail = new FakeMail();
        using var log = new LogFile(Settings(s =>
        {
            s.SendSummary = SummaryMailMode.Always;
            s.MailSubject = "{Company} | {LogName} | {Status}";
        }), new LogFileServices { Mail = mail });

        using (LogContext.Push("Company", "Demo Ltd"))
        {
            log.Summary("all good");
        }
        await log.FlushAsync();

        var sent = Assert.Single(mail.Sent);
        Assert.Equal("it@x", sent.To);
        Assert.Equal("Demo Ltd | Worker | OK", sent.Subject);
    }

    [Fact]
    public async Task Pending_errors_are_mailed_on_dispose()
    {
        var mail = new FakeMail();
        var log = new LogFile(Settings(), new LogFileServices { Mail = mail });
        log.Error("lost");
        log.Dispose();
        await Task.Delay(50);
        Assert.Single(mail.Sent);
    }

    [Fact]
    public async Task Critical_mail_is_throttled()
    {
        var mail = new FakeMail();
        var now = new DateTime(2026, 12, 3, 10, 0, 0);
        using var log = new LogFile(Settings(s => s.CriticalThrottleMinutes = 15), new LogFileServices { Mail = mail, Now = () => now });

        log.Critical("Db", "down");
        log.Critical("Db", "down again");
        await log.FlushAsync();
        Assert.Single(mail.Sent);

        now = now.AddMinutes(16);
        log.Critical("Db", "still down");
        await log.FlushAsync();
        Assert.Equal(2, mail.Sent.Count);
        Assert.Contains("CRITICAL", mail.Sent.Last().Subject);
    }

    [Fact]
    public async Task Two_instances_can_write_the_same_file()
    {
        using var a = new LogFile(Settings());
        using var b = new LogFile(Settings());
        var tasks = Enumerable.Range(0, 200).Select(i => Task.Run(() => (i % 2 == 0 ? a : b).Line("line " + i))).ToArray();
        await Task.WhenAll(tasks);
        await a.FlushAsync();
        await b.FlushAsync();
        Assert.Equal(200, File.ReadAllLines(a.CurrentFilePath!).Length);
    }

    [Fact]
    public async Task Table_without_database_reports_and_keeps_file_logging()
    {
        using var log = new LogFile(Settings(s => s.Table = "GRN_ITN_Log"));
        log.Line("still works");
        await log.FlushAsync();
        var text = File.ReadAllText(log.CurrentFilePath!);
        Assert.Contains("no database was given", text);
        Assert.Contains("still works", text);
    }

    [Fact]
    public async Task ILogger_adapter_writes_to_the_log()
    {
        using var log = new LogFile(Settings());
        using var provider = new LogFileLoggerProvider(log);
        var logger = provider.CreateLogger("Api.Controllers.ImportController");
        using (logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = "r1" }))
        {
            logger.LogInformation("Import {Key} started", "imp.Bank");
            logger.LogError(new Exception("bad"), "Import failed");
        }
        logger.LogDebug("ignored");
        await log.FlushAsync();

        var text = File.ReadAllText(log.CurrentFilePath!);
        Assert.Contains("[RequestId=r1] ImportController => Import imp.Bank started", text);
        Assert.Contains("ImportController => Import failed", text);
        Assert.DoesNotContain("ignored", text);
    }
}
