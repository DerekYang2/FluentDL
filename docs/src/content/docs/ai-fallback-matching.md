---
title: AI fallback matching
description: Configure optional bring-your-own-key OpenAI-compatible AI fallback matching across FluentDL Desktop and fluentdl-cli.
---

AI fallback matching is an optional, off-by-default feature that uses an OpenAI-compatible model endpoint you provide (bring your own API key or a local server such as Ollama) to rescue tracks when standard matching fails.

It works in both **FluentDL Desktop** and **`fluentdl-cli`** across Deezer, Qobuz, TIDAL, Spotify, and YouTube.

## When it runs

AI fallback matching is strictly failure-only:

- **Runs only on misses:** FluentDL always runs deterministic ISRC lookup and metadata matching first. The model is called only when those passes return no match (`NotFound`).
- **YouTube ordering:** On YouTube, enabled AI fallback runs after confident YouTube Music passes (searching official YouTube Music tracks first, then regular YouTube videos) and before looser third-party fan-video passes.
- **When it is skipped:** Never runs in `--strict-isrc` mode, on whole album rows, or on ISRC-only lookups without a track title.
- **Reviewable results:** Matches found via AI fallback appear under **Warning** (yellow) in the [Conversion Summary](/FluentDL/queue/#check-the-results) so you can inspect them side by side and roll back any mismatch.

## How it works and guardrails

Matching runs in two stages:

1. **Query proposal:** Sends only the source track metadata and asks the model for up to 3 short plain-text catalog queries (for example, translating or romanizing cross-script artist and title names such as Traditional/Simplified Chinese, Japanese, or Korean, or stripping remaster and soundtrack subtitles).
2. **Candidate verification:** Searches the target streaming service with those queries and asks the model to pick the exact ID of a real streamable track candidate, or `null` if none matches.

Deterministic guardrails validate every model selection before accepting it:

- Rejects covers, karaoke, tributes, backing tracks, mashups, piano/lofi/8-bit/music-box arrangements, dance practice videos, reactions, and tutorials.
- Rejects live, concert, remix, acoustic, instrumental, sped-up, slowed, demo, or a cappella versions unless the source track itself carries that qualifier.
- Enforces duration bounds and same-script title sanity checks.
- Enforces **HTTPS** for remote endpoints (plain HTTP is permitted only for `localhost` / loopback endpoints such as Ollama) and redacts API keys from logs.

## Supported provider presets

Any OpenAI-compatible `/chat/completions` endpoint works. Built-in presets prefill the endpoint URL:

| Preset (CLI shorthand) | Provider | Default endpoint | API key |
| --- | --- | --- | --- |
| `groq` | Groq | `https://api.groq.com/openai/v1` | Required |
| `gemini` | Google Gemini | `https://generativelanguage.googleapis.com/v1beta/openai` | Required |
| `openrouter` | OpenRouter | `https://openrouter.ai/api/v1` | Required |
| `xai` | xAI (Grok) | `https://api.x.ai/v1` | Required |
| `openai` | OpenAI | `https://api.openai.com/v1` | Required |
| `ollama` | Ollama (Local) | `http://localhost:11434/v1` | Optional |
| `custom` | Custom (LM Studio, self-hosted, etc.) | Your base URL | Required for remote HTTPS; optional for localhost |

## Set up in FluentDL Desktop

Open **Settings > Downloads > AI fallback matching**. The header button shows live status (**Off**, ready, or warning) and opens a detail flyout when clicked.

1. Turn on **Enable AI fallback matching**.
2. Pick a **Provider** preset (or **Custom**) to fill in **Endpoint URL**.
3. Enter your **API key** (leave empty for local servers such as Ollama that do not require one).
4. Press **Fetch models** to query the endpoint's `/models` list (non-chat speech, embedding, and image models are filtered out automatically), choose or type a model ID, and press **Add**.
5. **Optional: add multiple models in fallback order.** Models are tried top to bottom. Drag rows or use the up and down arrow buttons to change priority. FluentDL tracks per-(endpoint, model) rate-limit cooldowns automatically, stepping to the next model when one hits a rate limit or error.
6. **Optional: configure a Backup provider.** Expand **Backup provider (optional)** to add a second provider and ordered model list that takes over automatically if the primary provider hits rate limits, errors, or times out. Use **Test backup** or **Clear backup** to manage it.
7. Press **Save**, then press **Test** to verify connectivity against your configured models.

## Set up in FluentDL CLI

On Windows, `fluentdl-cli` inherits FluentDL Desktop's saved AI fallback settings read-only unless overridden in CLI config or environment variables. For standalone CLI setups, configure with `config set`:

```bash
# Preset shorthands expand automatically on endpoint keys (groq, gemini, openrouter, xai, openai, ollama)
fluentdl-cli config set llm-match-endpoint groq
fluentdl-cli config set llm-match-api-key --stdin

# List available chat models from your configured endpoint's /models API
fluentdl-cli config models

# Set one model or an ordered comma-separated fallback list
fluentdl-cli config set llm-match-model "llama-3.3-70b-versatile,llama-3.1-8b-instant"

# Optional backup provider
fluentdl-cli config set llm-match-fallback-endpoint gemini
fluentdl-cli config set llm-match-fallback-api-key --stdin
fluentdl-cli config models --fallback
fluentdl-cli config set llm-match-fallback-model "gemini-2.5-flash"

# Enable AI fallback matching and verify status
fluentdl-cli config set llm-match-enabled true
fluentdl-cli check-settings
```

`check-settings` reports `llmMatching: true` when AI fallback matching is enabled and at least one valid provider and model are configured.

You can also override any field for one run with environment variables: `FLUENTDL_LLM_MATCH_ENABLED`, `FLUENTDL_LLM_MATCH_ENDPOINT`, `FLUENTDL_LLM_MATCH_MODEL`, `FLUENTDL_LLM_MATCH_API_KEY`, `FLUENTDL_LLM_MATCH_FALLBACK_ENDPOINT`, `FLUENTDL_LLM_MATCH_FALLBACK_MODEL`, and `FLUENTDL_LLM_MATCH_FALLBACK_API_KEY`. See [Sign-in and configuration](/FluentDL/cli/configuration/#supported-config-keys-and-environment-variables).
