# Seth's AI Usage Monitor

Check how much usage you have left on Claude, OpenAI/Codex, Antigravity, Gemini, and Cursor from the Windows system tray. Drag an edge or corner to switch between [detailed cards](docs/screenshot-full.png), a [compact grid](docs/screenshot-compact.png), a [horizontal strip](docs/screenshot-mini-strip.png), and a vertical stack.

**[Download for Windows](#download)** · [Safety and privacy](#safety-and-privacy) · [Switch Claude Code accounts](#switch-claude-code-accounts) · [What's new](#whats-new)

![The overlay resizes from full view to a compact grid, a horizontal strip, and a vertical stack. Corp and Seth each have separate Anthropic and Fable cards.](docs/resize.gif)

Each Claude account gets a separate Fable card when Claude reports a Fable quota. In this demo, **Anthropic - Corp** has 32% left and **Fable - Corp** has 0% left. Both cards have a yellow border because Corp is active in Claude Code.

## Download

**[Download V1.23 for Windows (64-bit ZIP)](https://rtsoft.com/files/SethsAIUsageMonitor-win-x64.zip)** · Updated December 26, 2026

Extract the ZIP to a folder you can write to. After [checking the signature](#safety-and-privacy), run `SethsAIUsageMonitor.exe`. Right-click its tray icon to open [Settings](#accounts-and-usage).

## Switch Claude Code accounts

Click **Switch Claude CLI account** at the bottom of the full overlay, then **Add account** to save a login. Adding a login leaves the current one active.

To switch from **Seth** to **Work**, double-click the **Anthropic - Work** card title or right-click the overlay or tray icon and choose **Claude CLI account → Work**.

![Overlay menu with Seth checked and Work available under Claude CLI account](docs/screenshot-claude-menu.png)

New Claude Code sessions use **Work** right away. Restart open sessions to use the new login. The monitor keeps checking all enabled accounts, and Claude Desktop keeps its own login.

The yellow border appears only with two or more Claude accounts enabled. To hide it, uncheck **Settings → Anthropic → Highlight the active Claude account**. The menu check mark and **Claude Code active** label in full view still show which login you're using.

## Accounts and usage

In **Settings**, choose which providers appear, set the refresh interval, adjust the UI scale, and decide whether the overlay stays on top.

![Settings showing the refresh interval, UI scale, provider controls, and the option to highlight the active Claude account](docs/screenshot-settings.png)

- Each provider refreshes independently. Open **Logs** from the tray to investigate errors.
- Manage [Claude accounts](docs/screenshot-accounts.png) and [OpenAI accounts](docs/screenshot-openai-accounts.png) separately. Each has its own label and usage card. Adding OpenAI accounts leaves your usual Codex login alone.
- For prepaid Claude usage credits, choose **Settings → Anthropic → Accounts → Connect usage credits** next to the account, sign in on Claude, then select **Connect**. The app verifies the account and organization before showing the balance. Use **Reconnect credits** if the session expires or **Disconnect credits** to remove it.
- Yellow balances show purchased credits, separate from the remaining quota percentage. Claude subscription credits and ChatGPT credits appear on their account cards. **Anthropic API Credits** uses a separate Console login and card.

## What's new

- **V1.23** — Fixed an issue that could leave the active Claude account showing “unavailable” until you used Claude Code. The monitor now tries to renew an expired login at most once an hour per account to limit quota use.
- **V1.22** — Thanks to [Martin Samlenski](https://github.com/MartinSamlenski) for the [Claude Code account indicator and switching shortcuts](https://github.com/SethRobinson/AIUsageMonitor/pull/6)! The yellow border appears only with multiple enabled Claude accounts, and you can turn it off in Settings.
- **V1.21:** Settings are now saved with an atomic write (written to a temp file, flushed to disk, then renamed into place), so a power outage mid-save can't leave you with a broken settings file. If one is ever unreadable anyway, the app sets it aside and starts fresh instead of getting silently stuck with no tray icon.
- **V1.20:** Claude usage credits show up on your account's card (connect them from the Claude Accounts dialog). Also fixed some multi-account mixups.
- **V1.19:** Purchased ChatGPT credits show up on OpenAI cards.
- **V1.18:** Save multiple OpenAI accounts and monitor them separately. Account names now show on compact cards too.
- **V1.17:** Notices when you log into a different Claude account outside the app, so cards don't get mixed up.
- **V1.16:** Better layouts at all window sizes.
- **V1.15:** Resize the window from any edge, plus a new stacked layout for tall, narrow windows.

## Building from source

On Windows with the .NET 10 SDK, run `dotnet build` and then `dotnet run --project AIUsageMonitor.csproj`. I use `package-release.bat` with my signing setup to create the standalone Windows x64 ZIP.

For implementation details and tests, see [OpenAI accounts](docs/openai-accounts.md) and [Claude usage credits](docs/claude-usage-credits.md). Claude billing uses an undocumented website endpoint. Website changes or browser challenges can temporarily interrupt balance checks while quota monitoring continues.

## Safety and privacy

I sign the Windows executable as **Seth A. Robinson**. To check it, right-click the extracted `.exe`, open **Properties → Digital Signatures**, select my name and click **Details**. If the signature is missing or invalid, don't run it. You can also [build it from source](#building-from-source).

- **I don't collect telemetry.** The monitor reads local data and contacts your AI providers directly to check usage and refresh logins. It doesn't send credentials or usage data to my servers.
- **Keep saved logins private.** The monitor can use existing CLI logins and save additional accounts on your PC. Don't share account folders or `monitor.settings.json`, which can contain a Cursor Teams API key. Check logs for personal details before posting them.
- **The monitor can change Claude Code's configuration.** By default it installs a local status-line script if you don't already have a custom one. You can turn off automatic installation under **Settings → Anthropic**. Switching accounts backs up the current credentials and updates Claude Code's login and cached identity.
- **Some refreshes use a little quota.** Refreshing stale Claude data or checking the automatic Codex login can run a small CLI prompt. When the active Claude access token expires, the monitor can ask Claude Code to renew it even while usage checks are rate-limited. After a recovery attempt, the monitor waits at least one hour before sending another Claude prompt for that login, including through **Refresh Now**. Saved OpenAI accounts check quota without sending a prompt.

## AI Disclosure

This app was stupid easy to make. You could probably have AI make your own version too. I put mine on GitHub to stay organized and keep a backup.

This project was developed with significant assistance from AI tools.  I mean, you can still blame me (Seth) for bugs, but I just wanted to mention it.

## Credits

Created by Seth A. Robinson - [Homepage](https://www.rtsoft.com/) | [Blog](https://www.codedojo.com/) | [Twitter](https://twitter.com/rtsoft) | [Bluesky](https://bsky.app/profile/rtsoft.com) | [Mastodon](https://mastodon.gamedev.place/@rtsoft)

[Martin Samlenski](https://github.com/MartinSamlenski) added the active Claude Code account indicator and switching shortcuts in [PR #6](https://github.com/SethRobinson/AIUsageMonitor/pull/6).
