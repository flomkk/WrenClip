# Setting up YouTube uploads

WrenClip uploads through the **YouTube Data API v3**. This requires your own (free) Google Cloud project with
an OAuth client ID. Setup takes about 10 minutes and is only needed once.

## 1. Create a Google Cloud project

1. Open <https://console.cloud.google.com/> and sign in with the Google account that owns the
   YouTube channel.
2. Click the project picker in the top left → **New project** → name it, e.g. `WrenClip` → **Create**.
   Then make sure the new project is selected at the top.

## 2. Enable the YouTube Data API v3

1. Go to **APIs & Services → Library**.
2. Search for **YouTube Data API v3**, open it, and click **Enable**.

## 3. OAuth consent screen (“Google Auth Platform”)

1. Go to **APIs & Services → OAuth consent screen** (or **Google Auth Platform**).
2. **Branding:**
   - App name `WrenClip`, user support email = your address, and a developer contact email.
   - **Application home page**, **Privacy policy link** and **Authorized domains:** only needed for the
     “In production” status (step 5). In testing mode, leave them empty.
   - **Leave the logo empty.** With a logo, Google requires the app to be verified.
   - Terms of service are optional.

   WrenClip has no public web pages yet. For “In production”, put a home page and a privacy policy on a website
   of your own, for example based on [index.md](index.md) and [PRIVACY.md](PRIVACY.md), and enter their addresses
   and your domain.
3. **Audience:** user type **External**.
4. **Data access → Add scopes:** `https://www.googleapis.com/auth/youtube.upload`
   (display name “Manage your YouTube videos” / “youtube.upload”).
5. Publishing status, two options:
   - **Testing** (default): add your Google account under **Test users**.
     ⚠ In testing mode, refresh tokens expire after **7 days**; you then have to reconnect in WrenClip.
   - **In production** (recommended for regular use): **Audience** → “Publish app” (requires the branding details
     from step 2). Just confirm the note about verification: without Google's review, a warning appears during sign-in
     (“Google hasn’t verified this app”), but the sign-in stays valid. That is fine for personal use
     (limit: 100 users).
     If you were connected in testing mode before, click **Disconnect** in WrenClip and reconnect once.
     Otherwise the old token still expires after 7 days.

## 4. Create an OAuth client ID

1. Go to **APIs & Services → Credentials** (or **Google Auth Platform → Clients**).
2. **Create credentials → OAuth client ID**.
3. Application type: **Desktop app** (important, not “Web application”), name e.g. `WrenClip Desktop`.
4. Click **Create** and copy the **client ID** and **client secret**
   (or download the JSON file and take the values from there).

> According to Google, the “secret” of desktop apps is not truly secret. WrenClip still stores it encrypted in
> Windows Credential Manager and not in the database.

## 5. Connect WrenClip

1. Tray icon → **Settings…** → **YouTube**.
2. Paste the **OAuth client ID** and **OAuth client secret**.
3. **Connect to YouTube** → your browser opens the Google sign-in page.
   - Choose your account (and channel, if asked).
   - If you see “Google hasn’t verified this app”: **Advanced → Go to WrenClip (unsafe)**.
     It is your own app.
   - Allow access. The page then says “WrenClip is connected to YouTube ✔”.
4. Under **Output**, choose the mode **YouTube** or **Both**, then **Save**.

From now on, every recording and clip is added to the upload queue after it is saved
(visible under Settings → YouTube and in the tray icon tooltip).

## Google's limits

| Topic | Effect |
|---|---|
| **Unaudited API projects** | YouTube locks videos uploaded through the API from an unaudited project (created after July 28, 2020) to **Private**, even if “Public” is selected. Only Google's [YouTube API audit](https://support.google.com/youtube/contact/yt_api_form) lifts this. You can change the visibility in YouTube Studio afterwards if YouTube allows it. |
| **Quota** | 10,000 units per day by default; one upload costs about 1,600, so **about 6 uploads per day**. After that, WrenClip waits automatically and tries again every hour. |
| **File size** | Up to 256 GB or 12 hours per video. |

## Security

- The **refresh token** and **client secret** are stored only in Windows Credential Manager
  (Control Panel → Credential Manager → Windows Credentials,
  entries `WrenClip/YouTube/…`), encrypted with your Windows account.
- Access tokens exist only in memory (valid for about 1 hour).
- Sign-in uses PKCE and a redirect to `127.0.0.1` (reachable only locally).
- Only `youtube.upload` is requested – WrenClip can't delete or read anything.
- **Disconnect** in the settings revokes the token at Google and deletes it locally.
  Alternatively: <https://myaccount.google.com/permissions>.

## Troubleshooting

| Message | Cause / solution |
|---|---|
| `redirect_uri_mismatch` | The client type is not “Desktop app”. Create a new client of that type. |
| `access_denied` / “app is being tested” | Your own account is not listed under **Test users**. |
| “YouTube sign-in expired or revoked” (`invalid_grant`) | Testing mode: the 7-day limit was reached, or access was revoked. Reconnect. |
| “YouTube daily quota used up” | The quota is used up; WrenClip tries again later automatically. |
| `youtubeSignupRequired` | The Google account has no YouTube channel yet. Create one at youtube.com. |
| Upload stuck at “Waiting” | Check the log (`%LOCALAPPDATA%\WrenClip\logs\wrenclip.log`). Network errors are retried at growing intervals (up to 30 min), and the upload resumes at the last confirmed byte. |
