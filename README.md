# Clc.Logging

A lightweight .NET 10 setup library around NLog and Microsoft `ILogger<T>`. It removes repetitive path, file rotation, fallback and host integration code while leaving applications in control of layouts, targets, routing, providers and logging policy. There is no new logger interface, event model or configuration format. Release package versions come from Git tags; local builds default to `0.0.0-local`.

## Upgrading from v0.3.0-beta.1

Existing registrations keep their directories and daily filenames. For processes sharing a root, see [Separate web and worker output](#separate-web-and-worker-output). Replace any links or junctions in managed log paths with real directories and files before upgrading. A redirected file in a direct child of `Logs` now also requires that child's writer lock.

## Upgrading to v0.3.0-beta.1

1. Remove `MaxFileSizeBytes` and `MaxArchiveFiles` from `Logging:File`, including configuration overrides, and remove references to both properties from options callbacks. Rebuild consumers. Either key left in configuration causes registration to fail. The remaining settings are `Enabled` and `RetentionDays`.
2. Update log collectors and scripts to read `Logs/yyyy-MM-dd.log`, for example `Logs/2026-12-23.log`. Remove any `ConfigureNLog` overrides that add an application prefix or enable size rotation. A day's log can grow without a size limit.
3. Plan cleanup for existing prefixed and numbered logs. Clc.Logging leaves these files in place. It now determines age from the date in each daily filename, so copying or restoring an old daily log does not extend its retention. With the default of 30 days, cleanup keeps today and the previous 30 local calendar days.

## Standard application

Reference `Clc.Logging`. Web applications can use their Web SDK host; workers also reference `Microsoft.Extensions.Hosting` to construct a host.

```csharp
using Clc.Configuration;
using Clc.Logging;

var builder = WebApplication.CreateBuilder(args);
builder.AddClcConfiguration("clc-my-app");
builder.AddClcLogging();

await using var app = builder.Build();
await app.RunAsync();
```

For a worker, use `Host.CreateApplicationBuilder(args)`, the same two configuration/logging calls, register hosted services, and run `using var host = builder.Build(); await host.RunAsync();`. Workers require only `Microsoft.NETCore.App`; Clc.Logging has no ASP.NET Core framework dependency.

Both use the same `IHostApplicationBuilder` extension. Register once before `Build()`. The host owns this logging instance and disposes it with the host. Applications continue using ordinary `ILogger<T>`, message templates, scopes and `EventId`.

Clc.Configuration owns the application identity and external application configuration. After `AddClcConfiguration` or `AddClcConfigurationWithBootstrap` succeeds, parameterless `AddClcLogging()` retrieves the existing `ClcApplicationPaths`. Supply the directory name only once. Registration before successful initialization throws without invoking the callback or changing services, providers or filters. Logging does not infer identity from assemblies, executables, environment variables, configuration filenames or working directories. No `appsettings.json`, `nlog.config` or environment variable is required.

Explicit registration remains available without Clc.Configuration initialization:

```csharp
builder.AddClcLogging("clc-my-app");
// Or, with previously resolved ClcApplicationPaths:
builder.AddClcLogging(paths);
```

### Application roots and migration

Clc.Configuration selects the effective `ApplicationDataDirectory`, including any deployment override supported by the installed version. Clc.Logging appends `Logs` and optionally one directory name. It preserves the entire resolved root, including a literal `clc-` prefix. The same rule applies to `ClcLogging.Create(builder.GetClcApplicationPaths())` for caller ownership. An explicit name asks Configuration to resolve that name separately, so use the builder's paths when deployment selection matters.

| Effective application root on Windows | Daily file on 23 December 2026 |
| --- | --- |
| `C:\ProgramData\clc-my-app` (legacy) | `C:\ProgramData\clc-my-app\Logs\2026-12-23.log` |
| `C:\ProgramData\clc-apps\clc-api` | `C:\ProgramData\clc-apps\clc-api\Logs\2026-12-23.log` |
| `C:\ProgramData\clc-apps\sms-renewal-preview` | `C:\ProgramData\clc-apps\sms-renewal-preview\Logs\2026-12-23.log` |

The nested examples show the approved layout. Clc.Logging 0.3.0-beta.2 uses the supplied paths unchanged. Select a published Clc.Configuration version supporting `clc-apps` in the application and keep the logging call unchanged. The library's minimum Configuration dependency (0.1.0-beta.5) supports flat names. Standard callers on Configuration 0.1.0-beta.8 still supply `C:\ProgramData\clc\<id>`. Both older layouts remain valid inputs.

Coordinate the upgrade with provisioning and the managed toolkit where applicable. Update collectors and access for the effective `Logs` and `Logs\Worker` destinations at cutover. Keep historical logs separately. Logging never imports them or searches the previous parent. Leave unrelated `CLC` storage untouched.

### Separate web and worker output

Initialize Clc.Configuration once in each process using the same application identity and operational file. For example, OverDrive Weeder can keep its web registration and change just the service registration.

```csharp
// IIS web process
builder.AddClcLogging(); // Logs/yyyy-MM-dd.log

// In the separate Generic Host worker process
builder.AddClcLogging(options => options.File.Subdirectory = "Worker"); // Logs/Worker/yyyy-MM-dd.log
```

Remove the service's old `overdrive-service-` filename callback. A prefix alone still contends with the web writer. A caller-owned worker can use `ClcLogging.Create(paths, o => o.File.Subdirectory = "Worker")` and register that instance once. `DirectoryPath` reports the selected output directory. `ApplicationName` remains the application directory name.

`File.Subdirectory` is a code-only option so both processes can share settings. Null keeps ordinary output. Use 1–255 ASCII letters, digits, hyphens or underscores beginning with a letter or digit. Device names such as `CON`, `NUL`, `COM1` and `LPT1` are reserved. Empty names, paths, escapes, dots and whitespace fail validation before native configuration. Use distinct names even on case-insensitive filesystems.

## Plaintext and files

The default uses NLog's built-in `SimpleLayout`:

```text
2026-11-14 17:15:32.481 -05:00 [INFO] MyApp.Services.CatalogService - Catalog refreshed successfully.
```

Entries include local time with milliseconds and UTC offset, uppercase NLog level, logger/category and rendered message. Exceptions use NLog's native rendering, including inner exceptions and stack traces; they may span multiple lines. Structured properties, scopes, event IDs and other metadata remain available to native custom layouts without being forced into ordinary plaintext. There is no package-specific JSON logging or serializer. Applications wanting JSON can supply a native NLog JSON layout.

Files are UTF-8 without a BOM, appended across restarts:

```text
<ApplicationDataDirectory>/Logs/yyyy-MM-dd.log
C:\ProgramData\clc-my-app\Logs\2026-12-23.log
```

NLog appends to one file per local calendar day, including after a restart. The event date determines the filename. File size never triggers a rollover.

When a write opens a daily log, cleanup checks closed files named `yyyy-MM-dd.log` directly in the selected output directory. It deletes files with a date more than `RetentionDays` days before today in local time. File creation and modification times have no effect. Cleanup skips links, prefixed files and subdirectories. Keep other applications' daily files outside this directory. Clc.Logging disables NLog's native archive-count cleanup on the conventional `file` target, even when a `ConfigureNLog` callback sets `FileTarget.MaxArchiveFiles`.

By default, restarting preserves existing logs. Explicitly setting NLog's `DeleteOldFileOnStartup` on the `file` target resets the first output file. If that path is a daily log in the selected output directory, the reset also removes the other closed daily logs there regardless of age. A custom output path outside this convention resets only that file.

`ClcLogging.CreateForDirectory(absoluteApplicationDataDirectory)` appends `Logs` to an already resolved directory. The last application-directory segment supplies the application identity. Directory names are literal, including `${...}`.

### Writer ownership and deployment

One Clc.Logging instance at a time owns each conventional output directory. Its persistent `.clc-logging-writer.lock` holds an OS lock (Windows byte-range lock or Unix `flock`) from the first successful acquisition through daily rollover until the file target closes or the process exits. Leave the lock file in place. Its existence alone says nothing about ownership. A web recycle can overlap a worker writing normally to `Logs/Worker`.

During same-directory overlap or file-access failure, NLog's `FallbackGroupTarget` sends each affected event to stderr and retries on the next write. After handoff, new events go to the file. Stderr events are never replayed. The same fallback applies if NLog would rewrite a directory name, such as a Unix path containing a pipe. Disabled file output goes directly to stderr. File and stderr share the effective layout. Retain stderr to keep overlap events.

Deployment provisions the trusted application root, identities and permissions. Grant traversal and directory creation as needed, listing, lock file read/write, daily file creation and append, and deletion for retention within each writer's directory. The package uses existing permissions and never changes ACLs or ownership. Use local Windows or Linux filesystems. Keep `Logs`, the selected child, lock and output files free of links and reparse points. Managed writes check these paths before use and fall back on detected links. Protect the tree from replacement during operation. Path checks cannot prevent concurrent filesystem tampering. Network filesystems are unverified.

## Native customization

Set `Layout` to any native NLog layout. Null selects the default plaintext layout. The supplied instance is used directly, with normal NLog initialization and disposal, without wrapping, serialization or text transformation:

```csharp
using NLog.Layouts;

builder.AddClcConfiguration("clc-my-app");
builder.AddClcLogging(options =>
{
    options.Layout = new SimpleLayout("${level} | ${logger} | ${message}");
});
```

An application's existing `Layout` subclass, including an application-owned sanitizing layout, can be assigned the same way.

`ConfigureNLog` receives the actual instance-local `LoggingConfiguration` after conventional targets and rules are assembled and before activation. It runs once during configured-host registration, never during bootstrap. Use native NLog APIs to add, remove or replace targets, change layouts and modify routing or rules:

```csharp
using NLog.Targets;

builder.AddClcLogging(options =>
{
    options.ConfigureNLog = configuration =>
    {
        var file = configuration.FindTargetByName<FileTarget>("file");
        if (file is not null)
        {
            file.KeepFileOpen = false;
        }
        var console = new ConsoleTarget("application-console")
        {
            Layout = "${level} | ${logger} | ${message}",
            StdErr = true
        };
        configuration.AddRule(NLog.LogLevel.Error, NLog.LogLevel.Fatal, console);
    };
});
```

Conventional named targets are `file`, `stderr` and, when files are enabled, `file-with-stderr-fallback`. The default rule accepts Trace through Fatal, with normal `ILogger` filtering applied first. Native rules may further restrict or reroute those events. Direct rules targeting the conventional `file` are routed through `file-with-stderr-fallback` after `ConfigureNLog` returns, preserving the writer lease and stderr fallback. Removing a target's name alone does not remove references from native wrapper/rule collections; update those references too. To use only custom targets, clear conventional rules and add your own. `File.Enabled = false` does not prevent custom targets from working. Changes stay in this instance's `LogFactory`; the package never sets process-global `LogManager.Configuration`.

### Category routing and request logs

For a dedicated CLC API request file, use the managed destination for the request middleware and a separate console target for application events. Keep the middleware's sanitized route template and reviewed fields. Avoid raw URLs, query strings, tokens and bodies.

```csharp
builder.Logging.ClearProviders();
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
builder.Logging.AddFilter("System", LogLevel.Warning);
builder.AddClcLogging(options =>
{
    options.File.Subdirectory = "Requests";
    options.ConfigureNLog = config =>
    {
        config.LoggingRules.Single().LoggerNamePattern = "Clc.Api.RequestLoggingMiddleware";
        config.AddRule(NLog.LogLevel.Info, NLog.LogLevel.Fatal,
            new NLog.Targets.ConsoleTarget("application") { Layout = "${level} ${logger} ${message}" });
    };
});
```

This deliberately sends request events to both destinations. Review provider-specific and more-specific Microsoft filters as well. For SMS Renewal, use the root destination, set `options.LogLevels["Clc"] = LogLevel.Debug` and restrict the conventional rule to `"Clc.*"`. Keep any intended console routing separate. Replace global NLog startup and `UseNLog()` with one registration. SMS Renewal's hostless configuration reader adds a snapshot without registering paths. Migrate to builder initialization after checking configuration precedence, or pass the exact resolved paths explicitly.

For additional files in one host, add application-owned targets through `ConfigureNLog` and use disjoint paths under the resolved root. Each independent target needs its own concurrency, cleanup, fallback and sanitization policy, including during IIS overlap. Use the managed target for output requiring this package's guarantees. Changing its `FileName` retains the selected writer lock and cleanup boundary. With a named destination, paths outside it fall back to stderr. A legacy root callback targeting a file in a direct child also takes that child's lock before reset or write, without cleaning the child. Prefer `File.Subdirectory` to avoid taking both locks.

## Providers and filters

Registration adds one package-owned NLog provider alongside existing providers. It rejects duplicate Clc.Logging registration on the same builder. Retained providers with overlapping routing can deliver events to multiple destinations. Applications wanting only NLog can explicitly clear providers before registration:

```csharp
builder.Logging.ClearProviders();
builder.AddClcLogging();
```

The provider collection remains under application control after registration as well.

Standard Microsoft `Logging:LogLevel` configuration, provider-specific configuration and `AddFilter` rules remain effective. Existing rules are retained and rules added later work normally. Microsoft's provider specificity, longest category match and last equal-specificity rule determine the result. `None` disables matching categories. Clc.Logging reuses the host's native binding to its `Logging` section. With defaults disabled, it supplies any missing binding before application filters. Other configuration bindings retain their order. Filter options reload through Microsoft's options monitor. File options are read once at registration.

Without conflicting application policy, defaults are Information generally, Warning for `Microsoft`, Information for `Microsoft.Hosting.Lifetime`, and Warning for `System.Net.Http`. Category defaults fill gaps: explicit general `Default` or broader category rules take precedence, including over more-specific conventional defaults. Provider-specific rules keep native precedence. An application minimum other than Information is left alone and disables category-default insertion. A general wildcard rule such as `*Client=None` disables all three category defaults, including for other categories. Microsoft selects the matching rule. On each native options build or reload, Clc.Logging fills category gaps after application post-configuration and before application validators inspect the rules. Each filter notification reconciles those defaults with the final application policy. Clc.Logging checks the effective rules for registered providers before applying them during host build or reload. A malformed rule leaves the previous policy active. While native refresh is queued, startup logging and providers registered with the host enforce current restrictions on events and caller scopes. Providers can still create their own external scopes when caller scope capture is disabled. Providers with conflicting aliases for the same full type name wait for native refresh. Providers added after build through `ILoggerFactory.AddProvider` use the same policy checks. Microsoft's `LoggerFactory` handles dispatch behind the registered `ILoggerFactory` adapter. Code that previously cast the resolved service to `LoggerFactory` should use `ILoggerFactory` directly for logger creation and provider additions. This also covers factories that supply a complete policy directly or add rules after validation. No provider-specific package defaults or forced minimum/maximum are installed.

Standard Worker and Web hosts support the native singleton `LoggerFactory`, including `AddSingleton<ILoggerFactory, LoggerFactory>()` before or after `AddClcLogging`, with application options monitors, factories and caches. Repeated stock singleton registrations resolve through a single registration. The container builder must expose an `IServiceCollection`; the default Microsoft container supports registrations in its configuration callbacks. A selected factory registered by delegate or instance, a custom logger factory, or a host registration that replaces Clc.Logging's integration fails during build because its filtering or lifetime cannot be integrated through this path.

`options.LogLevels` contains configured general levels. Callback additions or changed values append native Microsoft filter rules at registration; unchanged entries remain managed by Microsoft's configuration provider. Use `builder.Logging.AddFilter(...)` for advanced policy and provider filters. Clearing the convenience dictionary does not remove application configuration rules.

```csharp
builder.AddClcLogging(options =>
{
    options.LogLevels["MyApp.Diagnostics"] = LogLevel.Debug;
});
builder.Logging.AddFilter("MyApp.Diagnostics.Quiet", LogLevel.None);
```

## File settings

Optional settings belong in the existing external application configuration:

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "MyApp.Diagnostics": "Debug"
    },
    "File": {
      "Enabled": true,
      "RetentionDays": 30
    }
  }
}
```

The displayed file settings are the defaults. `Enabled` accepts a Boolean. `RetentionDays` accepts 1–3650 days.

Unknown file settings and malformed values fail registration with the setting's name. General log levels must be named Microsoft levels, including `None`. The options callback runs after settings are read and validated. Its resulting values are validated again. It can also change `FlushTimeout` from its five-second default to a value greater than zero and at most one minute.

## Early startup and lifetime

Use a caller-owned instance before host construction and configuration loading. Bootstrap uses stderr without creating application directories or replaying events into the configured file. Dispose the host first; the instance remains available for an outer fatal handler until its owner disposes it:

```csharp
using Clc.Configuration;
using Clc.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

const string applicationDirectoryName = "clc-my-app";
ClcLogging? logging = null;
try
{
    logging = ClcLogging.Create(applicationDirectoryName);
    logging.Logger.LogInformation("Starting application");
    var builder = Host.CreateApplicationBuilder(args);
    builder.AddClcConfiguration(applicationDirectoryName);
    builder.AddClcLogging(logging);
    using var host = builder.Build();
    await host.RunAsync();
    return 0;
}
catch (Exception)
{
    var diagnostic = new Exception("Application stopped. Check configuration and directory access.");
    if (logging is null) { ClcLogging.WriteStartupFailure(diagnostic); }
    else { logging.LogFatal(diagnostic); }
    return 1;
}
finally { logging?.Dispose(); }
```

The name-based example assumes a fixed legacy root. When deployment selection can change the root, initialize Configuration first inside the same `try`, then call `ClcLogging.Create(builder.GetClcApplicationPaths())`. The catch still reports a safe diagnostic before any instance exists, even if `application.json` cannot load.

Caller-owned `Create`, `Create(paths)` and `CreateForDirectory` apply the options callback immediately to bootstrap defaults, then reapply it to fresh configuration-derived options during registration. This callback can execute twice and must not rely on one-time side effects. Assign an application-owned layout in that callback to preserve it in both phases, for example `ClcLogging.Create("clc-my-app", options => options.Layout = applicationSafeLayout)`.

A reference obtained from `logging.Logger` keeps the category `Clc.Logging.Startup` and writes only to the instance's NLog output throughout its lifetime.

- Before registration, it uses the bootstrap options and stderr.
- At caller-owned registration, it switches to the configured targets. Its initial policy includes native bindings, callback overrides, and directly available filter steps in registration order. A step that needs dependency injection and the application callbacks that follow it wait for host construction.
- During host operation, stop, and hosted-service disposal, ordinary events and `IsEnabled` follow the host's effective Microsoft filters for NLog, including reloads.
- During disposal of a standard Worker or Web host, caller-owned logging keeps filters and reloads active through disposal of services resolved after construction. If a predicate throws `ObjectDisposedException`, it uses the last recorded decision for that rule and level. A reload retains saved decisions while the same rule remains selected. After the host detaches, startup events use the recorded decisions and the current NLog routing. Disposing the caller-owned instance closes its targets and silences captured loggers. Accessing `Logger` on the disposed instance throws.

Set `ClcLoggingOptions.StartupTeardownPolicy` in the options callback passed to `ClcLogging.Create` or `CreateForDirectory` to control startup predicates during disposal. The optional callback takes a log level and returns `true` or `false` to supply the decision for the selected predicate. Return `null` to use the live predicate on a logging call or its last recorded decision when the host detaches. Microsoft still selects the rule and applies its threshold. Supply a side-effect-free callback that can read valid policy through disposal. Clc.Logging freezes explicit decisions after the inner host finishes disposing, including disposal of the host lifetime. Later startup events use the frozen results. A level with neither an explicit nor a recorded decision defaults to disabled.

For example, a disposer can update application-owned state read by the teardown policy even when it emits no log. A stateful native predicate can use a teardown policy that returns `null` while its state is valid, then supplies a safe decision when the dependency is disposed. With no explicit policy, Clc.Logging samples the selected predicate before container disposal. A reload that replaces the policy during sampling takes precedence. A level without a valid decision for the current rule stays disabled.

Each instance can register with one host. A competing registration fails before running callbacks. A failed registration permits a retry. A successful registration commits the instance even if the host later fails to build.

Host-owned registration validates settings and runs the options callback once. `ConfigureNLog` receives the instance-local configuration before activation. The standard Worker and Web builders attach filtering before opening targets for host constructors. Both synchronous and asynchronous host disposal attempt to close those targets after normal host disposal, even if a service disposer throws or the application cleared the logging providers. The original disposal exception is preserved. If logging cleanup also fails, disposal reports both failures. `StopAsync` leaves logging active.

The package uses the same instance for provider output, startup filters, target activation and cleanup. A later unkeyed `ClcLogging` registration can change what application code resolves from DI. Package ownership still follows its own instance. Registering a caller-owned instance leaves disposal with the caller, including after an exceptional host disposal.

If construction fails inside the host factory, Clc.Logging detaches caller-owned filters and releases its owned logging resources even if container cleanup throws. Caller-owned logging retains the attached static policy and observed predicate decisions for that policy. Failures outside the host factory, including a diagnostic callback that abandons a constructed host, are outside that cleanup boundary. Use caller ownership and an outer `finally` when cleanup must cover that path.

`Flush()` and `Dispose()` are safe to repeat. Each instance owns its NLog factory. Writes are synchronous with file auto-flush. A flush timeout cannot bound an operating system write already blocked.

`LogFatal()` bypasses Microsoft category, provider, and minimum-level filters and uses current NLog layouts and routing. Repeated calls with the same exception object are suppressed by that instance. It does not deduplicate exceptions previously logged through `ILogger`, arbitrary layouts or other providers. No automatic unhandled-exception logging is installed.

## Application policy and beta API changes

Applications own redaction, sanitization, credential handling and decisions about what may enter logs. Clc.Logging contains no redaction policy, secret-key list, request inspection or authentication-specific logic. Supply a native layout when output-boundary sanitization is required, including during caller-owned bootstrap. Other retained providers have their own output policies.

`WriteStartupFailure()` is an explicitly invoked, caller-controlled last resort when instance creation fails. It writes raw exception text directly to stderr, has no custom layout and is unsuitable for arbitrary sensitive exceptions without caller preparation.

Intentional earlier-beta changes: `ClcJsonLayout`, `ProcessOutputTarget`, `IncludeProperty` and `TransformText` are removed; conventional files use `.log`; providers and application filters are preserved; caller-owned callbacks run during bootstrap and registration; fatal deduplication covers repeated `LogFatal` calls only. Consumers such as `ssrs-web` can retain their own layout, but must review early messages, other providers and explicit raw startup-failure output under their own policy.

## Local verification

```powershell
dotnet restore Clc.Logging.slnx --locked-mode
dotnet build Clc.Logging.slnx -c Release --no-restore
dotnet test --solution Clc.Logging.slnx -c Release --no-build --no-restore
dotnet pack src/Clc.Logging/Clc.Logging.csproj -c Release --no-build --no-restore -o artifacts/packages
./scripts/Test-Package.ps1
./scripts/Test-ReleaseVersions.ps1
```

MSTest uses isolated temporary directories. `Test-Package.ps1` checks package contents, identity, repository/assembly metadata and hashes, restores fresh Worker and Web consumers from the artifact with an isolated package cache, and verifies plaintext and shutdown events. Worker also exercises a custom native layout, scopes/event properties and a target added through `ConfigureNLog`. Samples use package references, never project references; other dependencies come from NuGet.org.

The shared test-only `samples/ConfigurationFixture.cs` invokes the published Configuration assembly's existing internal initialization seams with temporary paths, then exercises public path retrieval and configuration-first logging registration. It avoids production ProgramData writes and adds no upstream API. Samples stay outside the main solution so clean builds do not depend on a previously packed artifact.

Package verification copies only the installed .NET 10 base runtime and native host into an isolated root, checks its runtime inventory, and runs both default and custom-layout Workers there. An ASP.NET framework dependency in the Worker runtime configuration or restored graph fails verification. `Test-ReleaseVersions.ps1` requires prerelease packing and consumption and verifies stable packing rejects the prerelease Configuration dependency with `NU5104`. Stable Logging packaging requires a suitable stable Configuration dependency. The package script evaluates local `PackageVersion` unless supplied `-PackageVersion <version>`.

## Release workflow

`.github/workflows/build-test-publish.yaml` follows the CLC `build-test-publish` pattern. Pull requests and pushes to `master` build/test on Windows and Linux, verify stable/prerelease package consumers, and pack/consume the evaluated CI version. Tags must be `v<major>.<minor>.<patch>` with an optional SemVer prerelease suffix, such as `v1.2.3-beta.2`; malformed versions, leading zeroes and build metadata are rejected. The tag supplies `Version` and `PackageVersion`; no project or README version edit is needed. Untagged CI uses `0.0.0-ci.<run>.<attempt>`.

On a tag push, both matrix runners check out the event SHA with full history. Before building, each fetches the named tag and current `master` from `origin`, peels the tag to a commit, and checks that the tag and checkout match the event commit. The commit must be reachable from the fetched `master`, including when it is an older ancestor. A missing ref, failed fetch or mismatch fails the build. Run `bash scripts/test_release_tag.sh` to exercise this check against temporary Git histories.

Publication requires a push that creates a version tag and successful Windows and Linux builds. The publish job downloads the verified Linux package from the same workflow run and checks its SHA-256 sidecar. Immediately before `NuGet/login@v1`, including on a publish-only retry, it fetches the tag and `master` again and repeats admission against the original event SHA. Only this job uses `nuget-production` and receives `id-token: write`. Pull requests and ordinary `master` pushes run CI only.

NuGet publication fails if the package version already exists, including when prerelease labels differ only by case. Investigate the published version and the earlier publication result before attempting another release.

### Administrator checklist

GitHub runs the workflow from the tagged revision. Someone allowed to create a release tag could point it at a modified workflow that omits admission. Tag creation is therefore a release authorization decision. Before tagging any commit on `master`, including an older one, the release actor should verify that it contains the admission workflow and passed Windows and Linux CI.

1. In **Settings → Rules → Rulesets**, create an **Active** branch ruleset for `master` (`refs/heads/master`). Require a pull request with **0 required approvals**. Leave **Require approval of the most recent reviewable push** off so a sole maintainer can merge after CI passes. Require `build and test (ubuntu-latest)` and `build and test (windows-latest)` from **GitHub Actions**, with branches up to date before merging. If the checks are absent from the picker, run PR CI once and select both successful checks. Enable **Block force pushes** and **Restrict deletions**. Leave the bypass list empty, including administrators. Equivalent enforced branch protection also works.
2. Create an **Active** tag ruleset for `v*` (`refs/tags/v*`) with **Restrict creations**. Give **Always allow** bypass only to the named GitHub user, release team, or GitHub App designated to create releases. Exclude general write, maintain and administrator roles.
3. Create a second **Active** tag ruleset for the same pattern with **Restrict updates** and **Restrict deletions**. Leave its bypass list empty so even authorized creators cannot move or delete published tags. Review inherited rules alongside these settings. [GitHub ruleset controls](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-rulesets/available-rules-for-rulesets)
4. In **Settings → Environments → nuget-production**, choose **Selected branches and tags** and add only a **Tag** rule for `v*`. Leave the branch allowlist empty. Keep unattended publication after authorized tag creation and successful CI, with required reviewers disabled.
5. In **nuget.org → Trusted Publishing**, confirm the `clcdpc` package owner controls `Clc.Logging` and the workflow's login identity `mfields` is authorized. Verify the GitHub policy fields are owner `clcdpc`, repository `clc-logging`, workflow filename `build-test-publish.yaml`, and environment `nuget-production`. [NuGet trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing)

Before tagging, verify the active [repository rulesets](https://github.com/clcdpc/clc-logging/rules) and [deployment environment settings](https://github.com/clcdpc/clc-logging/settings/environments). The package owner can verify the Trusted Publishing policy on nuget.org.

MIT; Central Library Consortium.
