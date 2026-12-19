---
title: Spotify
description: Match Spotify playlists to other services, set up developer credentials for the official API, and sign in for private playlists and uploads.
---

<!-- The Settings page in FluentDL links to #set-up-developer-credentials and #private-playlists. Renaming those headings breaks the links. -->

Spotify does not offer direct downloads. Search Spotify or paste a Spotify link, then [convert the tracks](/FluentDL/queue/#convert-to-another-service) to Deezer, Qobuz, TIDAL, or YouTube in the queue and download them from there.

Search, public links, and matching work without any setup through Spotify's web player. Adding your own developer app unlocks direct ISRC lookups, private playlists, and playlist uploads.

## Set up developer credentials

The official API uses a client ID and client secret from your own Spotify developer app. They do not expire.

:::note
Since February 2026, Spotify only allows developer apps for accounts with an active **Spotify Premium** subscription. With the official API, you can only load playlists that you own or collaborate on.
:::

### Create an app

1. Open your [Spotify developer dashboard](https://developer.spotify.com/dashboard) and press **Create app**.
2. Enter any name and description.
3. For **Redirect URIs**, enter `http://127.0.0.1:5543/callback` and press **Add**. FluentDL shows the same address under **Settings > Authentication > Spotify**.

   ![The Redirect URIs field in the Spotify dashboard](https://github.com/user-attachments/assets/4e0e9f62-499b-4932-8891-9b137c1c86d4)

4. Under **Which API/SDKs are you planning to use**, select **Web API**.

### Copy the client ID and secret

1. In the [dashboard](https://developer.spotify.com/dashboard), select your app and press **Settings**.
2. Copy the **Client ID**. Press **View client secret** and copy the **Client Secret**.

   ![The Client ID and the View client secret link](https://github.com/user-attachments/assets/e0aa3c32-ee91-499c-9ef4-b15c3b5227c6)

3. In FluentDL, open **Settings > Authentication > Spotify**, enter both values, and press **Save**.

Spotify's [getting started guide](https://developer.spotify.com/documentation/web-api/tutorials/getting-started) has more details on these credentials.

## Private playlists

To load private playlists and upload playlists to Spotify:

1. Save your [developer credentials](#set-up-developer-credentials), including the `http://127.0.0.1:5543/callback` redirect URI.
2. If your Spotify app is in Development Mode, add your Spotify account under **Settings > Users Management** in your app on the developer dashboard.
3. In FluentDL under **Settings > Authentication > Spotify**, press **Sign in** under **Sign in (optional)** and approve FluentDL in your browser.

FluentDL remembers the sign-in. Once signed in, FluentDL can load your private playlists and upload playlists from the [queue](/FluentDL/queue/#upload-a-playlist).

## Web player or official API

| | Web player (no setup) | Official API (your app) |
| --- | --- | --- |
| Needs | Nothing | Spotify Premium and a developer app |
| ISRCs | Looked up one track at a time (slower, can hit rate limits) | Included in every result |
| Playlists | Public playlists | Public playlists, plus private ones you own or collaborate on |
| Playlist upload | Not available | Available after signing in |
| Reliability | Can break when Spotify updates the web player | Stable |

If you already have Spotify Premium, there is no downside to using your own developer app.
