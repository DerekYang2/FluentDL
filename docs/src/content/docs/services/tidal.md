---
title: TIDAL
description: Sign in to TIDAL for downloads and playlists, choose download quality, and configure optional settings.
---

Search, links, previews, and conversions work with TIDAL without any setup.

Sign in with your TIDAL account for downloads, private playlists, and playlist uploads.

| Account | Downloads |
| --- | --- |
| Free | Cannot download |
| Subscription or trial | Up to 24-bit/192 kHz FLAC |

## Sign in to TIDAL

1. Open **Settings > Authentication > TIDAL** and press **Sign in**.
2. Sign in to your TIDAL account in the window that opens.
3. If TIDAL blocks the embedded window, press **Open in my browser instead**. After you sign in, the browser lands on a **Page not found** page. That is expected. Copy that page's full address, paste it into FluentDL, and press **Finish sign-in**.

FluentDL remembers the sign-in. Press the button again to sign out.

![Sign in for TIDAL downloads dialog](../../../assets/screenshots/settings-tidal-signin.png)

## Download quality

Choose your TIDAL download quality under **Settings > Downloads > Download Quality > TIDAL**:

- AAC 96 kbps
- AAC 320 kbps
- FLAC 16-bit/44.1 kHz
- Highest FLAC available (up to 24-bit/192 kHz)

## Optional settings

| Setting | When to use it |
| --- | --- |
| **Override download client ID** | Leave empty. Only set this if the default sign-in stops working. |
| **Search API** client ID and secret | Only needed if searches get rate limited. These are separate from your account sign-in and need no redirect URI. |
| **Country** | A two-letter code such as `US` or `GB`. Leave empty to use your Windows region. |
