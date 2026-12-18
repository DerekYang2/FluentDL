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

The repository ships an agent skill file at [`FluentDL.Cli/SKILL.md`](https://github.com/DerekYang2/FluentDL/blob/master/FluentDL.Cli/SKILL.md) that teaches AI coding agents how to run `fluentdl-cli` reliably.

### How to hook up an AI agent

1. Install `fluentdl-cli` on `PATH` and sign in once yourself (`fluentdl-cli auth login tidal|spotify` or `fluentdl-cli config set <key> --stdin`). Never paste tokens or passwords into an agent prompt.
2. Copy [`FluentDL.Cli/SKILL.md`](https://github.com/DerekYang2/FluentDL/blob/master/FluentDL.Cli/SKILL.md) into your agent's skills directory (for example `~/.config/opencode/skills/fluentdl-cli/SKILL.md` or `~/.claude/skills/fluentdl-cli/SKILL.md`), or reference it in your agent instructions.
3. Ask the agent to verify setup with `fluentdl-cli check-settings` before running searches, matches, or downloads.

`SKILL.md` guides agents through:

- Checking `check-settings` and `auth status` first without reading `settings.json` or printing secrets.
- Running a staged playlist conversion workflow: export with `playlists tracks`, pipe directly into `match --sources qobuz,tidal,deezer`, triage `exact` vs. `close`/`unverified` (checking `durationDeltaMs` and version mismatches) vs. `notFound`, rescue missing tracks with cleaned `search` queries or pinned `youtubeId` + `metadataUrl` YouTube fallbacks, and inspect every JSONL `done`/`error` line.
- Choosing `--artist` alongside `--title`, `--dry-run` before writes, and `--stdin` for credentials.
- Understanding the YouTube lossless gate, non-overwriting upgrades, OAuth caveats, and exit codes.

### Pros of using an agent with `fluentdl-cli`

- **Multi-step workflows from plain instructions:** An agent can export a playlist, compare matches across Qobuz, TIDAL, and Deezer, inspect `durationDeltaMs` and `matchKind`, and download only tracks that match your criteria.
- **Better handling of tricky misses:** When a track misses by ISRC (such as cross-script artist names or remaster subtitles), an agent can inspect `search` candidates, pick the right release, and retry with a direct catalog URL or ID.
- **Secret-safe inspection:** `check-settings`, `auth status`, and `config show` print booleans only, so an agent can diagnose missing logins without reading ARLs, tokens, or API keys.
- **Composable batch automation:** Strict JSON and JSONL stdout pairs cleanly with local library scripts, CSVs, and playlist diffs without scraping text.

### Cons and tradeoffs

- **Less readable for direct human terminal use:** Output is strict JSON and JSONL, so manual runs often benefit from piping through `jq` (or using the FluentDL desktop app for browsing).
- **Risk of unwanted downloads without guardrails:** An unchecked agent can fill disk space or download the wrong version on loose matches. Tell the agent to run `--dry-run` first or pass `--strict-isrc` for unattended runs.
- **Service rate limits:** Automated loops over large playlists can hit Qobuz, TIDAL, Deezer, or Spotify rate limits faster than interactive browsing.
- **Extra latency and model cost:** Routing simple one-off downloads through an agent takes more time and tokens than running `fluentdl-cli download <url>` directly.

## Host app integration

On Windows, release archives include a plugin manifest alongside `fluentdl-cli.exe`. Point a compatible host app at that manifest to register `fluentdl-cli` as a download action, playlist source, and stream provider.

## Passing values that start with `-`

When scripting arbitrary track titles or flags, use `--option=value` for values that may begin with `-` (for example `--title=-1` or `config set file-wildcard -- "- {title}"`) so the argument parser does not treat the value as another flag.
