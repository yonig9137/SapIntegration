# SapIntegration

SAP Business One integration platform: queues, importers, export, webhook, tasks, API, worker and SAP UI add-on.

The architecture is described in the project's architecture document. Code is added step by step through pull requests.

## Layout

```
Directory.Build.props / .targets   shared build settings, SAP version + platform selection
Interop/{SapVersion}/{x86|x64}/     SAP interop DLLs (not in git, see Interop/README.md)
src/Foundation/                     generic libraries, usable by any project (netstandard2.0 + net10.0)
  Foundation.Data                   SQL Server access: parameterized queries, ambient transactions, retry, app locks, schema scripts
  Foundation.Config                 local appsettings.json with auto-encrypted fields, settings store (JSON per code, layered inheritance)
  Foundation.Mail                   SMTP sender
  Foundation.Logging                Start/Header/Line/Warning/Error/Summary log to file, table and console; error file; summary/critical mail
tests/Foundation.Tests              unit tests
```

Build for a SAP version: `dotnet build -p:SapVersion=10 -p:SapPlatform=x64`, or a solution configuration named like
`Release-SAP10-x64`. Only projects with `<UseSapInterop>true</UseSapInterop>` use these values.

## Foundation in short

```csharp
// One Db per database, shared by everything.
var db = new Db(dbOptions);
var rows = await db.QueryAsync<QueueRow>("SELECT ... WHERE Status = @status", new { status = "New" });
await db.InTransactionAsync(async ct => { /* every call on db joins the transaction; retried as a unit on deadlock */ });
await using var docLock = await db.TryAcquireLockAsync("approval:" + docEntry, TimeSpan.FromSeconds(5));

// Local file: [Encrypt] fields are encrypted in the file on first load (DPAPI) and decrypted in memory.
var local = LocalConfig.Load<LocalSettings>("appsettings.json", new DpapiSecretProtector());

// Settings table: one row per code, JSON, inheritance by layers (lowest first).
var imp = await store.ResolveAsync<ImportSettings>(SettingsLayer.Row("Global", "default"), SettingsLayer.Row("Imp", "imp.BankLeumi"));

// Log
using var log = new LogFile(logSettings, new LogFileServices { Db = db, Mail = mailSender });
using (LogContext.Push("RunId", runId)) { log.Start("Daily"); log.Header("Orders"); log.Line("Order 17 created"); }
var code = log.Error("Orders", "Order 18 failed", ex);   // main line shows #CODE#, the error file has the stack trace
log.Summary("17 created, 1 failed");                     // summary mail according to SendSummary
```
