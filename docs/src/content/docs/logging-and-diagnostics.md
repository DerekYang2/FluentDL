---
title: Logging and diagnostics
description: Where FluentDL keeps its logs, what they contain, and how to share one in a bug report.
---

## Finding logs

Open **Settings > Diagnostics > Application logs** and press **Open folder**. Each day's log is named `fluentdl-YYYYMMDD.log`.

Installed copies of FluentDL store logs in the app's `LocalState\Logs` folder. Unpackaged runs (such as debugging from Visual Studio) store them in `%LOCALAPPDATA%\FluentDL\Logs`.

## What is in a log

FluentDL always logs startup, FFmpeg detection (`FFmpeg ready` or `FFmpeg unavailable`), crashes, download results, conversion failures, and queue save failures. Turn on **Verbose logging** before reproducing a bug to record more detail, then turn it off afterwards.

Logs never contain tokens, cookies, response bodies, or raw exception messages, and FluentDL never uploads logs automatically. Read a log before sharing it anyway.

A new log file starts each day or when the active file reaches 5 MB. FluentDL keeps the 10 most recent files. If FluentDL cannot write logs, Settings displays a warning.

## For developers

- Use `ILogger<T>` in injected services and Serilog's `Log` in static code. Use constant message templates, and do not log whole models, settings, URLs, or exception messages.
- FluentDL logs each exception's type and stack trace without file paths or line numbers. Release builds need no extra symbols for this.
- Run the logging tests from the repository root with `dotnet test FluentDL.Core.Tests/FluentDL.Core.Tests.csproj`.
