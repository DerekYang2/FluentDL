---
title: Scripting and AI agents
description: Parse fluentdl-cli JSON and JSONL streams, build batch JSON payloads, and use SKILL.md with AI coding agents.
---

`fluentdl-cli` is designed for clean scripting, automation, and AI agent workflows.

## Output contract: stdout vs. stderr

- **stdout** contains only structured JSON or JSON Lines (JSONL), UTF-8 encoded without a BOM.
- **stderr** receives interactive prompts, token-rotation notices, and diagnostics.

Pipelines can parse stdout directly (for example with `jq` or Python) without filtering out log lines.

## Batch JSON input (`download` and `match`)

Pass a JSON file with `fluentdl-cli download --input tracks.json --out ~/Music` or pipe the same JSON to stdin:

```json
{
  "protocolVersion": 1,
  "items": [
    {
      "id": 1,
      "title": "Dreams",
      "artists": ["Fleetwood Mac"],
      "album": "Rumours",
      "isrc": "USWB11301111",
      "metadataUrl": "https://open.spotify.com/track/0ofHAoxe9vBkTCp2UQIavz",
      "youtubeId": "optional11ch"
    }
  ]
}
```

- `id` is any caller-chosen integer used to correlate stdout JSONL `progress`, `done`, and `error` events back to that input item. It is not a streaming-service track ID.
- `metadataUrl` (a Spotify, TIDAL, Qobuz, or Deezer track URL) tags the downloaded audio with clean catalog metadata and square cover art when `--tag-from-input` is set (or automatically during YouTube fallback).
- `youtubeId` pins a specific YouTube video ID if the download falls back to YouTube.
- Items with `"owned": true` are skipped unless you pass `--include-owned`.

### JSONL event stream

During `download`, stdout emits one compact JSON object per line:

- `status`: high-level run status updates.
- `progress`: per-item matching and download progress correlated by `id`.
- `done`: per-item completion with the saved file path and matched source details.
- `error`: per-item or fatal run errors.

Use `--dry-run` first when testing uncertain metadata matches or new scripts.

## Using with AI coding agents (`SKILL.md`)

The repository ships an agent skill file at [`FluentDL.Cli/SKILL.md`](https://github.com/DerekYang2/FluentDL/blob/master/FluentDL.Cli/SKILL.md) that teaches AI coding agents how to run `fluentdl-cli` reliably:

- Checking `check-settings` and `auth status` first without reading `settings.json` or printing secrets.
- Running a staged playlist conversion workflow: export with `playlists tracks`, pipe directly into `match --sources qobuz,tidal,deezer`, triage `exact` vs. `close`/`unverified` (checking `durationDeltaMs` and version mismatches) vs. `notFound`, rescue missing tracks with cleaned `search` queries or pinned `youtubeId` + `metadataUrl` YouTube fallbacks, and inspect every JSONL `done`/`error` line.
- Choosing `--artist` alongside `--title`, `--dry-run` before writes, and `--stdin` for credentials.
- Understanding the YouTube lossless gate, non-overwriting upgrades, OAuth caveats, and exit codes.

Copy `FluentDL.Cli/SKILL.md` into your agent's skills directory (or point your agent at it) to enable `fluentdl-cli` workflows.

## Host app integration

On Windows, release archives include a plugin manifest alongside `fluentdl-cli.exe`. Point a compatible host app at that manifest to register `fluentdl-cli` as a download action, playlist source, and stream provider.

## Passing values that start with `-`

When scripting arbitrary track titles or flags, use `--option=value` for values that may begin with `-` (for example `--title=-1` or `config set file-wildcard -- "- {title}"`) so the argument parser does not treat the value as another flag.
