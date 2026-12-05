# ASF BulkMatch

An ArchiSteamFarm 7.x plugin that finds 1:1 trading-card matches and sends every matched offer automatically. It is the ASF-side equivalent of the patched ASF-STM userscript, with per-bot scheduling, throttling, cancellation and dry-run built in.

Built and compiled against **ASF 7.0.0.11 / .NET 11**.

## Match sources

| Source | Config | How it works |
| --- | --- | --- |
| Your own bots | `MatchOwnBots` (default `true`) | Reads each online bot's inventory with `Actions.GetInventory`. |
| ASF public listing | `MatchListing` (default `true`) | Fetches the public `/Api/Listing/Bots` endpoint the userscript uses, then reads each listed bot's Steam inventory with `ArchiWebHandler.GetInventoryAsync`. Honours `MatchableTypes` and `MaxTradeHoldDuration`. |
| Steam friends | `MatchFriends` (default `false`) | Enumerates `Bot.SteamFriends`, then reads each friend's inventory. Friends trade without a token; private inventories are skipped. |

Within a game's card set, the lowest owned count across card types is the set you keep and anything above that is surplus. A surplus card from one of your bots is paired with a surplus card of the same game, type and rarity from a target, validated with `Trading.IsFairExchange`, and sent with `ArchiWebHandler.SendTradeOffer` using the target's token.

All targets are filtered by `AppIDs` and `Blacklist`.

## Automatic matching for specific bots

Two ways to enable it; both can be combined, with the bot's own JSON winning on conflicts.

**Global map in `ASF.json`** — name the bots and their intervals:

```json
{
  "ASFBulkMatch": {
    "AutoIntervalMinutes": 30,
    "AutoBots": {
      "farmer1": { "IntervalMinutes": 20 },
      "GEM": { "DryRun": true },
      "killaboi": true
    }
  }
}
```

A bare `true` uses the default interval. Each named bot runs a matching cycle on its own timer, using itself as the source and all other online bots plus listing/friends as targets.

**Per-bot setting in `BotName.json`** — add an `ASFBulkMatch` section next to the bot's normal settings:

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
| `IntervalMinutes` | `AutoIntervalMinutes` or `30` | Minutes between matching cycles; minimum 1. |
| `DryRun` | `false` | `true` logs planned trades without sending. |
| `RunImmediately` | `false` | Run once as soon as the bot modules initialize, then follow the timer. |

Changing either config file restarts that bot's schedule. `BULKMATCHAUTO` lists the active schedules. Automation skips a cycle when the bot is disconnected, and shares the same single-run gate as manual commands, so cycles never overlap. The interval is measured **from the end of the previous run**, so a slow scan cannot stack up overlapping cycles.

## Auto-update

The plugin implements `IGitHubPluginUpdates` and points at `killerboyyy777/ASF-BulkMatch`. ASF reads releases through its unauthenticated GitHub client, so the repository is public; making it private will silently stop auto-update from seeing releases.

To enable it, add the plugin assembly name to ASF's plugin update whitelist in `ASF.json`:

```json
{
  "PluginsUpdateMode": 0,
  "PluginsUpdateList": ["ASF-BulkMatch"]
}
```

Then use `updateplugins` or wait for ASF's normal update check. Releases must be tagged with the exact assembly version (for example `1.3.0.0`) and contain `ASF-BulkMatch-V7.zip` with the DLL at the archive root — the release workflow does this on tag push. Custom plugins are not updated unless listed.

## Commands

All commands require `Master` access.

| Command | Effect |
| --- | --- |
| `BULKMATCHDRY [bot names]` | Scan and log every planned trade. Nothing is sent. |
| `BULKMATCH [bot names]` | Scan and send all planned offers sequentially. |
| `BULKMATCHSTOP` | Stop the manual run and any automated runs currently executing. Schedules themselves stay active. |
| `BULKMATCHCANCEL` | Cancel all offers this plugin tracked since the last ASF restart. |
| `BULKMATCHSTATUS` | Show manual-run state and tracked-offer count. |
| `BULKMATCHAUTO` | Show per-bot schedules. |

With no bot names, `BULKMATCH` uses every online bot. Run `BULKMATCHDRY` before enabling a send schedule on a bot you have not tested.

## Full configuration (`ASF.json`)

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
    "CacheMinutes": 10,
    "MaxErrors": 3,
    "InventoryCacheMinutes": 30,
    "OfferCheckIntervalMinutes": 5,
    "OfferExpiryHours": 24,
    "DeclineThreshold": 3,
    "AutoBlacklist": true,
    "MaxActiveOffers": 5,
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
| `Enabled` | `true` | `false` disables manual `BULKMATCH` entirely. |
| `MatchOwnBots` | `true` | Match between bots in this ASF process. |
| `MatchListing` | `true` | Match with bots on the public ASF listing. |
| `MatchFriends` | `false` | Match with friends of each participating bot. |
| `DelayMs` | `5000` | Pause after each sent offer. Raise if Steam rejects offers. |
| `ScanDelayMs` | `1500` | Pause between listing/friend inventory reads; the main rate-limit guard. |
| `MaxOffers` | `50` | Cap on offers per run. |
| `MaxCardsPerOffer` | `25` | Cap on cards in one offer (hard cap 255). |
| `MaxListingBots` | `50` | How many listing bots to scan. |
| `MaxTradeHold` | `15` | Skip listing bots whose trade hold exceeds this. |
| `CacheMinutes` | `10` | Reuse listing inventories within this window. |
| `MaxErrors` | `3` | Stop scanning after this many failed inventory reads. |
| `InventoryCacheMinutes` | `30` | Reuse cached inventories, including after offers are accepted. |
| `OfferCheckIntervalMinutes` | `5` | How often sent offers are reconciled with Steam. |
| `OfferExpiryHours` | `24` | Cancel active offers older than this. |
| `DeclineThreshold` | `3` | Listing-bot declines before automatic blacklisting. |
| `AutoBlacklist` | `true` | Enable the decline-based blacklist. |
| `MaxActiveOffers` | `5` | Outgoing offer cap per bot (Steam's limit is 5). |
| `CancelOnStop` | `false` | `BULKMATCHSTOP` also cancels sent offers. |
| `Message` | `ASF BulkMatch` | Trade offer message. |
| `AppIDs` | `[]` | Empty means all games. |
| `Blacklist` | `[]` | SteamIDs never matched (listing bots and friends). |
| `AutoIntervalMinutes` | `30` | Default interval for `AutoBots` entries. |
| `AutoBots` | `{}` | Bot names to automation settings. |

ASF's config watcher restarts bots when `ASF.json` changes, as with any config edit.

## Rate-limit and safety design

- All scans and sends are strictly sequential; automated cycles cannot overlap with manual runs.
- `ScanDelayMs` throttles foreign inventory reads, listing inventories are cached, and `MaxErrors` cuts short a failing scan.
- `DelayMs`, `MaxOffers` and `MaxCardsPerOffer` bound each sending burst.
- `DryRun` is available both per command and per automated bot.
- The `BULKMATCHCANCEL` shortcut uses in-memory IDs only; lifecycle records are persisted separately in `BotDatabase`.

## Offer lifecycle and live inventory

Every sent offer is recorded with its partner, timestamp and asset IDs, and persisted in ASF's per-bot `BotDatabase`. A background monitor reconciles those records against `ArchiWebHandler.GetTradeOffers`:

- **Accepted** — the cached inventory of both sides is updated immediately: you lose the cards you gave and gain the cards you received. Incoming trades accepted by ASF update the same cache through `IBotTradeOfferResults`.
- **Declined** — a listing bot's decline count increases. After `DeclineThreshold` declines it is added to the automatic blacklist, saved with the bot database, and skipped by future runs.
- **Active past `OfferExpiryHours`** (default 24) — the offer is cancelled, as it is when the partner lands in the blacklist. Cancellation only happens for offers Steam still reports as active.
- **Expired, cancelled, reverted or invalid** — the record is dropped.

Caches are keyed by SteamID and reused within `InventoryCacheMinutes`, so repeated cycles do not re-download the same inventories. Offers are also capped at Steam's five active outgoing offers per account.

## Installation

1. Copy `bin/Release/net11.0/ASF-BulkMatch.dll` into `C:\ASF\core\plugins\ASFBulkMatch\`.
2. Restart ASF.
3. Confirm `ASF BulkMatch loaded` in the startup log.

Do not leave loose DLLs directly in `plugins\` — ASF scans subfolders recursively.

## Building

```powershell
& "C:\Users\Jona\.dotnet\dotnet.exe" build ASF-BulkMatch.csproj -c Release
```

`net11.0` with compile-only references to `ArchiSteamFarm.dll` and `SteamKit2.dll` from the generic 7.0.0.11 release. Rebuild after upgrading ASF — V7 plugins are not compatible with V6.

## Limitations

- Only surplus cards are matched; complete sets are left alone.
- One asset per card class is offered, even when a class has more than one surplus copy.
- Friend inventories that are private are skipped.
- `BULKMATCHCANCEL` only knows offers sent since the last ASF restart.
- A successful HTTP response from `SendTradeOffer` does not prove Steam accepted the offer; check your sent offers.
