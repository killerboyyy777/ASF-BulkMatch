# ASF BulkMatch

An ArchiSteamFarm 7.x plugin that finds 1:1 trading-card matches and sends the offers automatically. It adds per-bot scheduling, throttling, cancellation and a dry run. It was inspired by the patched ASF-STM userscript.

The project targets ASF 7.0.0.12 and .NET 11. It is built against the generic ASF variant and tested on both generic and OS-specific builds. Listing requests use `HttpClient` and manual `JsonDocument` parsing, and offer tracking writes JSON text directly, so both work on trimmed OS-specific builds. Friend enumeration uses reflection against `SteamKit2.SteamFriends`, whose methods are trimmed out of OS-specific builds; `MatchFriends` requires generic ASF and logs a warning when unsupported.

## Read this first

ASF's own ItemsMatcher is faster, more complete and far better tested than this plugin. This plugin scans inventories one bot at a time and compares them locally. It gets slower as inventories grow. A bot with tens of thousands of items can take minutes to scan, and scanning listing bots makes that longer.

If the official matcher does what you need, use it instead. If ASF has been useful to you, consider [donating to ASF](https://github.com/JustArchiNET/ArchiSteamFarm#donate). This plugin exists for the bulk send and scheduling behaviour of the userscript, not as a replacement for the matcher.

## Match sources

| Source | Config | How it works |
| --- | --- | --- |
| Your own bots | `MatchOwnBots`, default `true` | Reads each online bot's inventory with `Actions.GetInventory`. |
| ASF public listing | `MatchListing`, default `true` | Fetches the public `/Api/Listing/Bots` endpoint the userscript uses, then reads each listed bot's Steam inventory with `ArchiWebHandler.GetInventoryAsync`. Respects `MatchableTypes` and `MaxTradeHoldDuration`; `MatchEverything` bots skip the `MatchableTypes` check but are still limited to trading cards. |
| Steam friends | `MatchFriends`, default `false` | Enumerates `Bot.SteamFriends` and reads each friend's inventory. Friends trade without a token. Private inventories are skipped. |

Within each game, card type and rarity group, the lowest owned count across card classes is the set you keep. Anything above that is surplus. A swap pairs a surplus card from one side with a card that side needs from the other side's surplus, within the same game, type and rarity, so both badge sets move closer to complete. Listings marked `MatchEverything` waive the target's need check, but your bot still receives a card it needs. `Trading.IsFairExchange` checks the bundle, then `ArchiWebHandler.SendTradeOffer` sends it with the target's token.

`AppIDs` filters every inventory. `Blacklist` filters own bots, listing bots and friends. The automatic blacklist is written only from listing failures.

## Automatic matching for specific bots

You can set schedules in `ASF.json`, in a bot's own JSON, or in both. The bot's JSON wins when both define the same value.

Global map in `ASF.json`:

```json
{
  "ASFBulkMatch": {
    "AutoIntervalMinutes": 30,
    "AutoBots": {
      "MainBot": { "IntervalMinutes": 20 },
      "TradeBot": { "DryRun": true },
      "AltBot": true
    }
  }
}
```

A bare `true` uses the default interval. Each named bot runs a matching cycle from its own timer. It uses itself as the source and every other online bot, plus listing bots and friends, as targets.

Per-bot setting in `BotName.json`, next to the bot's normal settings:

```json
{
  "Enabled": true,
  "SteamLogin": "...",
  "ASFBulkMatch": {
    "Enabled": true,
    "IntervalMinutes": 45,
    "DryRun": false,
    "RunImmediately": false
  }
}
```

| Automation key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` when an entry exists | `false` disables the schedule for that bot. |
| `IntervalMinutes` | `AutoIntervalMinutes` or `30` | Minutes between matching cycles, minimum 1. |
| `DryRun` | `false` | Logs planned trades without sending. |
| `RunImmediately` | `false` | Runs once when the bot modules initialize, then follows the timer. |

Changing either config file restarts that bot's schedule. `BULKMATCHAUTO` lists the active schedules. Automation skips a cycle when the bot is disconnected, and uses the same single-run gate as manual commands, so cycles do not overlap. The interval starts when the previous run ends, so a slow scan cannot stack up cycles.

## Auto-update

The plugin implements `IGitHubPluginUpdates` and points at `killerboyyy777/ASF-BulkMatch`. ASF reads releases through its unauthenticated GitHub client, so this repository is public. A private repository would make auto-update unable to see releases.

Add the plugin assembly name to ASF's plugin update whitelist in `ASF.json`:

```json
{
  "PluginsUpdateMode": 0,
  "PluginsUpdateList": ["ASF-BulkMatch"]
}
```

Then run `updateplugins` or wait for ASF's normal update check. ASF does not update custom plugins unless you list them.

Releases must be tagged with the exact numeric assembly version, for example `1.5.6.0`, and contain `ASF-BulkMatch-V7.zip` with the DLL at the archive root. Pushing a tag builds and publishes that asset. The release workflow has no manual dispatch and rejects tags that are not numeric or do not match `<Version>` in `ASF-BulkMatch.csproj`, so a stray tag push cannot become GitHub's latest release and break auto-update.

## Commands

All commands require `Master` access.

| Command | Effect |
| --- | --- |
| `BULKMATCHDRY [bot names]` | Scans and logs every trade that passes the same capacity, cooldown and token checks as a live run. Nothing is sent. |
| `BULKMATCH [bot names]` | Scans and sends all planned offers one at a time. |
| `BULKMATCHSTOP` | Stops the manual run and any automated runs in progress. With `CancelOnStop`, also cancels the offers sent by that run. Schedules stay active. |
| `BULKMATCHCANCEL [bot name]` | Cancels tracked offers. Without a bot name, it uses the bot the command came from. |
| `BULKMATCHSTATUS` | Shows manual run state, the persisted offer count and the in-session offer count. |
| `BULKMATCHAUTO` | Shows per-bot schedules. |

With no bot names, `BULKMATCH` uses every online bot. Run `BULKMATCHDRY` before enabling a send schedule on a bot you have not tested.

## Full configuration in ASF.json

```json
{
  "ASFBulkMatch": {
    "Enabled": true,
    "MatchOwnBots": true,
    "MatchListing": true,
    "MatchFriends": false,
    "DelayMs": 5000,
    "ScanDelayMs": 1500,
    "MaxOffers": 50,
    "MaxCardsPerOffer": 25,
    "MaxListingBots": 50,
    "MaxTradeHold": 15,
    "MaxErrors": 3,
    "InventoryCacheMinutes": 30,
    "OfferCheckIntervalMinutes": 5,
    "OfferExpiryHours": 24,
    "DeclineThreshold": 3,
    "AutoBlacklist": true,
    "AutoBlacklistExpireHours": 0,
    "MaxActiveOffers": 29,
    "MaxOffersPerPartner": 4,
    "PartnerCooldownHours": 6,
    "CancelOnStop": false,
    "Message": "ASF BulkMatch",
    "AppIDs": [],
    "Blacklist": [],
    "AutoIntervalMinutes": 30,
    "AutoBots": {}
  }
}
```

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | `false` disables manual `BULKMATCH`. |
| `MatchOwnBots` | `true` | Matches between bots in this ASF process. |
| `MatchListing` | `true` | Matches bots on the public ASF listing. |
| `MatchFriends` | `false` | Matches friends of each participating bot. |
| `DelayMs` | `5000` | Pause between sent offers. Raise it if Steam rejects offers. |
| `ScanDelayMs` | `1500` | Pause between listing and friend inventory reads. |
| `MaxOffers` | `50` | Cap on offer attempts per run, including sends that fail or lack a token. |
| `MaxCardsPerOffer` | `25` | Cap on cards in one offer, hard cap 127 so one forced offer stays under Steam's 255-item total limit. |
| `MaxListingBots` | `50` | How many listing bots to scan. |
| `MaxTradeHold` | `15` | Skips listing bots whose trade hold exceeds this. |
| `CacheMinutes` | ignored | Legacy key kept for compatibility. It has no effect; use `InventoryCacheMinutes`. |
| `MaxErrors` | `3` | Stops scanning after this many failed inventory reads. |
| `InventoryCacheMinutes` | `30` | Reuses cached inventories. Sent, accepted, declined and expired offers update or invalidate cached inventories and subtract assets reserved by active offers. |
| `OfferCheckIntervalMinutes` | `5` | How often sent offers are reconciled with Steam. |
| `OfferExpiryHours` | `24` | Cancels active offers older than this. |
| `DeclineThreshold` | `3` | Failed scans before an automatic blacklist entry is added. |
| `AutoBlacklist` | `true` | Enables the automatic blacklist. |
| `AutoBlacklistExpireHours` | `0` | Hours before an automatic entry expires. `0` keeps it permanently. |
| `MaxActiveOffers` | `29` | Outgoing active offer cap per bot. Steam allows 30; this leaves one slot free. Counts `Active` and `CreatedNeedsConfirmation`, excludes escrow. |
| `MaxOffersPerPartner` | `4` | Maximum active offers from one bot to the same recipient. Steam allows 5; this leaves one slot free. |
| `PartnerCooldownHours` | `6` | Minimum hours before the same source bot can offer to the same partner again. |
| `CancelOnStop` | `false` | `BULKMATCHSTOP` also cancels the offers sent by the run it stops. |
| `Message` | `ASF BulkMatch` | Trade offer message. |
| `AppIDs` | `[]` | Empty means all games. |
| `Blacklist` | `[]` | SteamIDs the plugin never matches. |
| `AutoIntervalMinutes` | `30` | Default interval for `AutoBots` entries. |
| `AutoBots` | `{}` | Bot names and their automation settings. |

ASF restarts bots when `ASF.json` changes, as with any config edit.

## Rate limits and safety

Scans and sends run one at a time. Automated cycles cannot overlap with manual runs. `ScanDelayMs` spaces out foreign inventory reads, inventory data is cached, and `MaxErrors` ends a scan that keeps failing. Each match is sent as soon as it is found rather than saved until the end of the scan. At most one offer is sent per recipient per run, merging multiple qualifying swaps up to `MaxCardsPerOffer` into that offer. `DelayMs`, `MaxOffers`, `MaxActiveOffers` and `MaxOffersPerPartner` bound sending. `PartnerCooldownHours` skips repeat offers to the same source and partner. `DryRun` applies the same capacity, cooldown and token checks as a live run; it skips `SendTradeOffer` and the post-send tracking, confirmation and strike bookkeeping. `BULKMATCHCANCEL` uses offer records persisted in `BotDatabase`; only the in-session counter is memory-only.

## Offer lifecycle and inventory cache

Every sent offer is recorded with its partner, timestamp and asset IDs in the bot's `BotDatabase`. A background monitor checks those records against `ArchiWebHandler.GetTradeOffers`.

**Mobile confirmation.** When Steam requires a 2FA confirmation for a sent offer, the plugin calls `HandleTwoFactorAuthenticationConfirmations` for those offer IDs and records which offers need it. The offer monitor retries confirmations only for tracked offers flagged as requiring mobile confirmation. Offers sent by older versions without that flag are not retried.

**Accepted.** Cached inventories of both sides are updated when present: you lose the cards you gave and gain the cards you received. The active-offer slot and asset reservation for that offer are released immediately. Incoming trades accepted by ASF update the bot's own cache through `IBotTradeOfferResults`.

**Declined or failed.** A listing bot gets at most one strike per scan, whether an offer was declined or the send failed. After `DeclineThreshold` separate scans with a strike, its SteamID goes into the automatic blacklist. The blacklist is saved to every bot's database and merged on startup. `AutoBlacklistExpireHours` sets a lifetime for that entry; `0` means it never expires. A successful offer does not clear strikes.

**Active past `OfferExpiryHours`**, which defaults to 24, or active to a blacklisted partner. The plugin cancels the offer. It only cancels offers Steam still reports as `Active`, `CreatedNeedsConfirmation` or `InEscrow`.

**Expired, cancelled, reverted or invalid.** The plugin drops the record, releases the active-offer slot and asset reservations, and invalidates both sides' cached inventories so the next match reads fresh data.

Inventories are cached by SteamID and reused within `InventoryCacheMinutes`, so repeated cycles do not download the same inventories again. Sending an offer updates both sides' inventories and reserves the traded asset IDs until the offer reaches a terminal state; assets in active offers loaded from `BotDatabase` are also excluded from matching. Each bot is capped at `MaxActiveOffers`, default 29, and `MaxOffersPerPartner`, default 4.

## Installation

Every release attaches `ASF-BulkMatch.dll` directly and also provides `ASF-BulkMatch-V7.zip` containing the same DLL. The DLL runs on both generic and OS-specific ASF builds, except `MatchFriends`, which requires generic ASF.

1. Download `ASF-BulkMatch.dll` from the latest release, or build it yourself.
2. Create `plugins/ASFBulkMatch/` under your ASF directory.
3. Copy the DLL into that folder. The file name must stay `ASF-BulkMatch.dll` so ASF's plugin updater can replace it.
4. Restart ASF.
5. Check the startup log for `BulkMatchPlugin loaded. Commands: ...`. You can also send `BULKMATCHSTATUS` through the console, Steam chat or IPC.
6. Add `ASF-BulkMatch` to `PluginsUpdateList` in `ASF.json` if you want ASF to update it automatically.

PowerShell example for a local Windows ASF in `<ASF directory>`:

```powershell
New-Item -ItemType Directory -Force "<ASF directory>\plugins\ASFBulkMatch" | Out-Null
Copy-Item ".\ASF-BulkMatch.dll" "<ASF directory>\plugins\ASFBulkMatch\" -Force
```

Stop ASF before replacing the DLL. Do not leave loose DLLs directly in `plugins\`, since ASF scans subfolders for assemblies. Do not store backups inside `plugins\` either.

## Building

Requires the .NET 11 SDK; `dotnet --version` should report 11.x. An older SDK fails with a framework error.

```powershell
dotnet build ASF-BulkMatch.csproj -c Release
```

The project targets `net11.0`. It uses compile-only references to `ArchiSteamFarm.dll` and `SteamKit2.dll` from the generic 7.0.0.12 release. Run `tools/fetch-refs.ps1` first to fetch them; that step needs network access because the reference DLLs are not committed. Rebuild when you upgrade ASF, since V7 plugins do not work with V6.

## Limitations

Only swaps that improve badge progress are matched: one side gives a surplus card and receives a card it needs, and the other side does the same unless it is marked `MatchEverything`. Complete sets are left alone. Multiple qualifying swaps are merged into one offer per recipient, capped by `MaxCardsPerOffer`. Private friend inventories are skipped. `BULKMATCHCANCEL` reads tracked offers from `BotDatabase`, so it still works after an ASF restart. Friend matching is unsupported on trimmed OS-specific ASF builds. A successful HTTP response from `SendTradeOffer` does not prove that Steam accepted the offer, so check your sent offers.

Scanning cost grows with inventory size, and the plugin has much less testing than the official matcher. Prefer the official matcher where it fits your needs.

## Links

- [ASF trading and ItemsMatcher documentation](https://github.com/JustArchiNET/ArchiSteamFarm/wiki/Trading)
- [ItemsMatcher source](https://github.com/JustArchiNET/ArchiSteamFarm/tree/main/ArchiSteamFarm.OfficialPlugins.ItemsMatcher)
- [Donate to ASF](https://github.com/JustArchiNET/ArchiSteamFarm#donate)
- [ASF-STM userscript on GreasyFork](https://greasyfork.org/en/scripts/404754-asf-stm), the original inspiration
- [ASF-STM-Enhancement source](https://github.com/iBreakEverything/ASF-STM-Enhancement)
