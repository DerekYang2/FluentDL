---
title: Qobuz
description: Sign in to Qobuz with your ID and token, keep the token working, and what each Qobuz account can download.
---

<!-- The Settings page in FluentDL links to #get-your-id-and-token. Renaming that heading breaks the link. -->

You can search Qobuz and match tracks to it without an account. Sign in with your ID and token from the Qobuz web player for downloads, private playlists, and playlist uploads.

| Account | Downloads |
| --- | --- |
| Free | 30-second previews only |
| Subscription | FLAC up to 24-bit/192 kHz |

## Get your ID and token

The screenshot shows Microsoft Edge. Other Chromium-based browsers work the same way.

1. Log in to the [Qobuz web player](https://play.qobuz.com/).
2. Open the developer tools (**F12**) and go to the **Application** tab.
3. In the sidebar, expand **Local Storage** and select `https://play.qobuz.com`.
4. Select the `localuser` entry. Its value contains `id` (7 digits) and `token` (86 characters).

![The localuser entry in Edge's developer tools](https://github.com/user-attachments/assets/f308b812-2e47-4888-96a9-459eb9cd6c90)

In FluentDL, open **Settings > Authentication > Qobuz**, enter the **ID** and **Token**, and press **Save**.

## Keep your token working

Every ID and token belongs to an app ID and secret from the Qobuz web player. When Qobuz updates its web player app ID and secret, older tokens stop working unless FluentDL still has the app ID and secret they belong to.

:::tip
On the same day you copy your ID and token, press **Capture Current App ID/Secret**, then press **Save**. FluentDL stores those values alongside your token so it keeps working after Qobuz updates its web player.
:::
