using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Composition;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Core;
using ArchiSteamFarm.Plugins.Interfaces;
using ArchiSteamFarm.Steam;
using ArchiSteamFarm.Steam.Data;
using ArchiSteamFarm.Steam.Exchange;
using ArchiSteamFarm.Web.GitHub.Data;
using SteamKit2;

namespace ASFBulkMatch;

[Export(typeof(IPlugin))]
internal sealed partial class BulkMatchPlugin : IASF, IBot, IBotCommand, IBotModules, IGitHubPluginUpdates {
	private const string ListingURL = "https://asf.justarchi.net/Api/Listing/Bots";
	private static readonly SemaphoreSlim RunSemaphore = new(1, 1);
	private static readonly ConcurrentDictionary<ulong, byte> SentOffers = new();
	private static readonly ConcurrentDictionary<string, byte> LoadedBots = new();
	private static readonly ConcurrentDictionary<string, AutomationEntry> Automation = new();
	private static readonly ConcurrentDictionary<string, CancellationTokenSource> AutomatedRuns = new();
	private static CancellationTokenSource? ActiveRun;
	private static string CurrentScanId = Guid.NewGuid().ToString("N");

	private PluginConfig Config { get; set; } = new();

	[JsonInclude]
	public string Name => nameof(BulkMatchPlugin);

	public string RepositoryName => "killerboyyy777/ASF-BulkMatch";

	[JsonInclude]
	public Version Version => typeof(BulkMatchPlugin).Assembly.GetName().Version ?? new Version(1, 5, 6, 0);

	public Task<ReleaseAsset?> GetTargetReleaseAsset(Version asfVersion, string asfVariant, Version newPluginVersion, IReadOnlyCollection<ReleaseAsset> releaseAssets, CancellationToken cancellationToken = default) {
		ReleaseAsset? preferred = releaseAssets.FirstOrDefault(asset => string.Equals(asset.Name, "ASF-BulkMatch-V7.zip", StringComparison.OrdinalIgnoreCase));
		ReleaseAsset? fallback = preferred ?? releaseAssets.FirstOrDefault(asset => asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

		return Task.FromResult(fallback);
	}

	public Task OnLoaded(CancellationToken cancellationToken = default) => Task.CompletedTask;

	public Task OnASFInit(IReadOnlyDictionary<string, JsonElement>? additionalConfigProperties = null, CancellationToken cancellationToken = default) {
		if (additionalConfigProperties != null && additionalConfigProperties.TryGetValue(nameof(ASFBulkMatch), out JsonElement configElement) && configElement.ValueKind == JsonValueKind.Object) {
			Config = new PluginConfig(configElement);
		}

		ASF.ArchiLogger.LogGenericInfo($"{Name} loaded. Commands: BULKMATCH, BULKMATCHDRY, BULKMATCHSTOP, BULKMATCHCANCEL, BULKMATCHSTATUS, BULKMATCHAUTO.");
		StartOfferMonitor();

		foreach (AutomationEntry entry in Automation.Values.ToList()) {
			ConfigureAutomation(entry.Bot, entry.BotConfig);
		}

		return Task.CompletedTask;
	}

	public Task OnBotInit(Bot bot, CancellationToken cancellationToken = default) {
		StartOfferMonitor();

		return Task.CompletedTask;
	}

	public Task OnBotDestroy(Bot bot, CancellationToken cancellationToken = default) {
		StopAutomation(bot.BotName);
		LoadedBots.TryRemove(bot.BotName, out _);

		return Task.CompletedTask;
	}

	public Task OnBotInitModules(Bot bot, IReadOnlyDictionary<string, JsonElement>? additionalConfigProperties = null, CancellationToken cancellationToken = default) {
		if (LoadedBots.TryAdd(bot.BotName, 0)) {
			LoadBotState(bot);
		}

		JsonElement? botConfig = null;
		if (additionalConfigProperties != null && additionalConfigProperties.TryGetValue(nameof(ASFBulkMatch), out JsonElement botElement) && botElement.ValueKind == JsonValueKind.Object) {
			botConfig = botElement;
		}

		ConfigureAutomation(bot, botConfig);

		return Task.CompletedTask;
	}

	private void ConfigureAutomation(Bot bot, JsonElement? botConfig) {
		StopAutomation(bot.BotName);

		BotAutomationConfig? automation = Config.AutoBots.TryGetValue(bot.BotName, out BotAutomationConfig? global) ? global : null;

		if (botConfig is JsonElement element && element.ValueKind == JsonValueKind.Object) {
			automation = BotAutomationConfig.Parse(element, automation ?? new BotAutomationConfig(Config.DefaultAutoIntervalMinutes));
		}

		if (automation == null || !automation.Enabled || automation.IntervalMinutes < 1) {
			return;
		}

		var entry = new AutomationEntry(new CancellationTokenSource(), automation.IntervalMinutes, automation.DryRun, automation.RunImmediately, bot, botConfig);
		Automation[bot.BotName] = entry;

		ASF.ArchiLogger.LogGenericInfo($"[{Name}] {bot.BotName}: automated matching {automation.IntervalMinutes} minute(s) after each run, dry run: {automation.DryRun}.");

		_ = Task.Run(() => AutomationLoop(bot, entry), CancellationToken.None);
	}

	private static void StopAutomation(string botName) {
		if (Automation.TryRemove(botName, out AutomationEntry? entry)) {
			try {
				entry.Cts.Cancel();
			} catch (ObjectDisposedException) {
				// The owning loop already disposed it.
			}
		}

		if (AutomatedRuns.TryRemove(botName, out CancellationTokenSource? run)) {
			try {
				run.Cancel();
			} catch (ObjectDisposedException) {
				// The run already finished.
			}
		}
	}

	private async Task AutomationLoop(Bot bot, AutomationEntry entry) {
		try {
			TimeSpan interval = TimeSpan.FromMinutes(entry.IntervalMinutes);

			if (entry.RunImmediately) {
				for (byte attempt = 0; attempt < 20 && !bot.IsConnectedAndLoggedOn && !entry.Cts.IsCancellationRequested; attempt++) {
					await Task.Delay(TimeSpan.FromSeconds(30), entry.Cts.Token).ConfigureAwait(false);
				}
			} else {
				await Task.Delay(interval, entry.Cts.Token).ConfigureAwait(false);
			}

			while (!entry.Cts.IsCancellationRequested) {
				try {
					await TriggerAutomated(bot, entry).ConfigureAwait(false);
				} catch (OperationCanceledException) when (!entry.Cts.IsCancellationRequested) {
					// BULKMATCHSTOP cancelled this run only; keep the schedule alive.
				} catch (Exception e) when (e is not OperationCanceledException) {
					ASF.ArchiLogger.LogGenericWarning($"[{Name}] Automated run for {bot.BotName} failed: {e.Message}");
				}

				// The next cycle starts only after this one has fully finished.
				await Task.Delay(interval, entry.Cts.Token).ConfigureAwait(false);
			}
		} catch (OperationCanceledException) {
			// Automation was disabled or the bot was destroyed.
		}
	}

	private async Task TriggerAutomated(Bot bot, AutomationEntry entry) {
		if (!bot.IsConnectedAndLoggedOn) {
			return;
		}

		using CancellationTokenSource runCts = CancellationTokenSource.CreateLinkedTokenSource(entry.Cts.Token);
		AutomatedRuns[bot.BotName] = runCts;

		try {
			string result = await RunBulkMatch(new[] { bot }, runCts.Token, entry.DryRun).ConfigureAwait(false);
			bot.ArchiLogger.LogGenericInfo($"[{Name}] automated run: {result}");
		} finally {
			if (AutomatedRuns.TryGetValue(bot.BotName, out CancellationTokenSource? current) && ReferenceEquals(current, runCts)) {
				AutomatedRuns.TryRemove(bot.BotName, out _);
			}
		}
	}

	public async Task<string?> OnBotCommand(Bot bot, EBotUserAccess access, string message, string[] args, ulong steamID = 0, CancellationToken cancellationToken = default) {
		if (args.Length == 0) {
			return null;
		}

		string command = args[0].ToUpperInvariant();

		if (access < EBotUserAccess.Master) {
			return command is "BULKMATCH" or "BULKMATCHDRY" or "BULKMATCHSTOP" or "BULKMATCHCANCEL" or "BULKMATCHSTATUS" or "BULKMATCHAUTO" ? "This command requires Master access." : null;
		}

		if (command is "BULKMATCHSTATUS") {
			string state = ActiveRun == null ? "No manual run active." : "A manual BULKMATCH run is active. BULKMATCHSTOP will cancel it at the next offer.";

			return $"{state} {GetTrackedOfferCount()} persisted offers, {SentOffers.Count} in this session.";
		}

		if (command is "BULKMATCHAUTO") {
			return Automation.IsEmpty
				? "No bots have automated matching enabled. Set AutoBots in ASF.json or an ASFBulkMatch section in a bot .json."
				: string.Join("; ", Automation.Select(entry => $"{entry.Key}: every {entry.Value.IntervalMinutes} min, dry run {entry.Value.DryRun}"));
		}

		if (command is "BULKMATCHCANCEL") {
			return await CancelTrackedOffers(ResolveCommandBot(bot, args), cancellationToken).ConfigureAwait(false);
		}

		if (command is "BULKMATCHSTOP") {
			try {
				ActiveRun?.Cancel();
			} catch (ObjectDisposedException) {
				// The run already finished.
			}

			foreach (CancellationTokenSource run in AutomatedRuns.Values) {
				try {
					run.Cancel();
				} catch (ObjectDisposedException) {
					// The run already finished.
				}
			}

			return Config.CancelOnStop ? "Stop requested; sent offers will also be cancelled." : "Stop requested at the next offer. Use BULKMATCHCANCEL to cancel what was already sent.";
		}

		if (command is not "BULKMATCH" and not "BULKMATCHDRY") {
			return null;
		}

		if (!Config.Enabled) {
			return $"{Name} is disabled in ASF.json.";
		}

		string[] botNames = args.Skip(1).ToArray();
		HashSet<Bot>? bots = botNames.Length > 0 ? Bot.GetBots(string.Join(',', botNames)) : Bot.GetBots("@ONLINE");

		if (bots == null || bots.Count == 0) {
			return "No online bots found.";
		}

		using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		if (Interlocked.CompareExchange(ref ActiveRun, linked, null) != null) {
			return "A BULKMATCH run is already active. Use BULKMATCHSTOP first.";
		}

		try {
			return await RunBulkMatch(bots, linked.Token, command is "BULKMATCHDRY").ConfigureAwait(false);
		} finally {
			Interlocked.CompareExchange(ref ActiveRun, null, linked);
		}
	}

	private static Bot ResolveCommandBot(Bot fallback, string[] args) => args.Length > 1 ? Bot.GetBot(args[1]) ?? fallback : fallback;

	private async Task<string> RunBulkMatch(IReadOnlyCollection<Bot> bots, CancellationToken cancellationToken, bool dryRun) {
		bool acquired;
		try {
			acquired = await RunSemaphore.WaitAsync(0, cancellationToken).ConfigureAwait(false);
		} catch (OperationCanceledException) {
			return "BULKMATCH stopped by user.";
		}

		if (!acquired) {
			return "Another BULKMATCH operation is still finishing.";
		}

		var context = new RunContext(Config, dryRun, cancellationToken);

		try {
			CurrentScanId = context.ScanId;

			IReadOnlyCollection<Bot> onlineBots = Bot.BotsReadOnly?.Values.Where(bot => bot.IsConnectedAndLoggedOn).ToList() ?? bots.Where(bot => bot.IsConnectedAndLoggedOn).ToList();
			HashSet<Bot> sourceBots = bots.Where(bot => bot.IsConnectedAndLoggedOn).ToHashSet();

			foreach (Bot bot in onlineBots) {
				cancellationToken.ThrowIfCancellationRequested();

				List<Asset>? inventory = await GetOwnInventory(bot, null, cancellationToken).ConfigureAwait(false);
				if (inventory == null) {
					continue;
				}

				var view = new InventoryView(bot.SteamID, inventory);
				context.Views[bot.SteamID] = view;

				if (sourceBots.Contains(bot)) {
					context.SourceBots.Add(bot);
					context.Capacities[bot.BotName] = await SyncCapacity(bot, cancellationToken).ConfigureAwait(false);
				}
			}

			if (context.SourceBots.Count == 0) {
				return "No online bot returned an inventory.";
			}

			int errors = 0;
			HashSet<ulong> ownSteamIDs = Bot.BotsReadOnly?.Values.Select(bot => bot.SteamID).ToHashSet() ?? new HashSet<ulong>();

			if (Config.MatchOwnBots) {
				foreach (Bot bot in onlineBots) {
					cancellationToken.ThrowIfCancellationRequested();
					if (IsBlacklisted(bot.SteamID) || !context.Views.TryGetValue(bot.SteamID, out InventoryView? view)) {
						continue;
					}

					await SendMatchesForTarget(context, new MatchTarget(bot.BotName, bot.SteamID, null, null, bot), view).ConfigureAwait(false);
				}
			}

			Bot scanner = context.SourceBots.First();

			if (Config.MatchListing) {
				List<ListingBot>? listing = await GetListing(scanner, cancellationToken).ConfigureAwait(false);
				if (listing == null) {
					ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not fetch the ASF listing; continuing without it.");
				} else {
					IEnumerable<ListingBot> eligible = listing.Where(entry => entry != null && entry.SteamID != 0 && !ownSteamIDs.Contains(entry.SteamID) && !IsBlacklisted(entry.SteamID) && entry.MaxTradeHoldDuration.HasValue && entry.MaxTradeHoldDuration.Value <= Config.MaxTradeHold);

					foreach (ListingBot entry in eligible.Take(Config.MaxListingBots)) {
						cancellationToken.ThrowIfCancellationRequested();
						if (errors >= Config.MaxErrors || context.Attempted >= Config.MaxOffers) {
							break;
						}

						List<Asset>? foreign = await GetListingInventory(scanner, entry.SteamID, cancellationToken).ConfigureAwait(false);
						if (foreign == null) {
							errors++;
							if (errors >= Config.MaxErrors) {
								ASF.ArchiLogger.LogGenericWarning($"[{Name}] Too many listing inventory errors, stopping scan.");

								break;
							}

							continue;
						}

						HashSet<EAssetType>? allowed = null;
						if (!entry.MatchEverything) {
							var allowedTypes = new HashSet<EAssetType>();
							foreach (byte type in entry.MatchableTypes ?? new List<byte>()) {
								if (Enum.IsDefined(typeof(EAssetType), type)) {
									allowedTypes.Add((EAssetType) type);
								}
							}

							if (allowedTypes.Count > 0) {
								allowed = allowedTypes;
							}
						}

						var target = new MatchTarget($"listing:{entry.Nickname ?? entry.SteamID.ToString()}", entry.SteamID, entry.TradeToken, allowed, null, entry.MatchEverything);
						var targetView = new InventoryView(entry.SteamID, foreign, GetReservedAssetIDs(entry.SteamID));
						context.Views[entry.SteamID] = targetView;

						await SendMatchesForTarget(context, target, targetView).ConfigureAwait(false);
						await Task.Delay(Config.ScanDelayMs, cancellationToken).ConfigureAwait(false);
					}
				}
			}

			if (Config.MatchFriends) {
				foreach (Bot bot in bots) {
					cancellationToken.ThrowIfCancellationRequested();
					if (errors >= Config.MaxErrors || context.Attempted >= Config.MaxOffers) {
						break;
					}

					if (!bot.IsConnectedAndLoggedOn) {
						continue;
					}

					foreach (ulong friendID in GetFriendIDs(bot)) {
						cancellationToken.ThrowIfCancellationRequested();
						if (errors >= Config.MaxErrors || context.Attempted >= Config.MaxOffers) {
							break;
						}

						if (ownSteamIDs.Contains(friendID) || IsBlacklisted(friendID)) {
							continue;
						}

						List<Asset>? foreign = await GetForeignInventory(bot, friendID, cancellationToken).ConfigureAwait(false);
						if (foreign == null) {
							errors++;
							if (errors >= Config.MaxErrors) {
								ASF.ArchiLogger.LogGenericWarning($"[{Name}] Too many friend inventory errors, stopping scan.");

								break;
							}

							continue;
						}

						var target = new MatchTarget($"friend:{friendID}", friendID, null, null, null);
						var targetView = new InventoryView(friendID, foreign, GetReservedAssetIDs(friendID));
						context.Views[friendID] = targetView;

						await SendMatchesForTarget(context, target, targetView).ConfigureAwait(false);
						await Task.Delay(Config.ScanDelayMs, cancellationToken).ConfigureAwait(false);
					}
				}
			}

			return dryRun
				? $"BULKMATCH dry run: {context.Sent} planned offers passed the same checks as a live run; none sent. See the ASF log for each trade."
				: $"BULKMATCH finished: {context.Sent} sent, {context.Failed} failed, of {context.Attempted} attempted offers. {GetTrackedOfferCount()} offers tracked for BULKMATCHCANCEL.";
		} catch (OperationCanceledException) {
			if (!dryRun && Config.CancelOnStop) {
				await CancelTrackedOffersForSources(context.SourceBots, context.ScanId).ConfigureAwait(false);
			}

			return "BULKMATCH stopped by user.";
		} finally {
			RunSemaphore.Release();
		}
	}

	private async Task SendMatchesForTarget(RunContext context, MatchTarget target, InventoryView targetView) {
		if (context.UsedTargets.Contains(target.SteamID) || context.Attempted >= context.Config.MaxOffers) {
			return;
		}

		context.UsedTargets.Add(target.SteamID);

		PendingTrade? trade = BuildTradeForTarget(context, target, targetView);
		if (trade == null) {
			return;
		}

		if (!context.Capacities.TryGetValue(trade.Source.BotName, out BotCapacity? sourceCapacity) || sourceCapacity.Slots <= 0) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] {trade.Source.BotName} is out of free offer slots.");

			return;
		}

		if (sourceCapacity.PartnerCounts.TryGetValue(target.SteamID, out int activeToPartner) && activeToPartner > 0) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Skipping {target.Name}: an offer to that partner is already active.");

			return;
		}

		if (IsPartnerCoolingDown(trade.Source.SteamID, target.SteamID)) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Skipping {target.Name}: partner cooldown is still active.");

			return;
		}

		context.Attempted++;
		string? token = await ResolveTradeToken(trade, context.CancellationToken).ConfigureAwait(false);
		bool tokenRequired = !target.Name.StartsWith("friend:", StringComparison.Ordinal);

		if (!tokenRequired || !string.IsNullOrEmpty(token)) {
			if (context.DryRun) {
				CommitCapacity(trade.Source.BotName, target.SteamID, null);
				context.Sent++;
				UpdateViewsForTrade(context, trade);
				ASF.ArchiLogger.LogGenericInfo($"[{Name}] DRY RUN: {trade.Source.BotName} -> {target.Name}, {trade.Give.Count} card(s), apps: {string.Join(", ", trade.Give.Select(asset => asset.RealAppID).Distinct())}");
			} else {
				(bool Success, HashSet<ulong>? TradeOfferIDs, HashSet<ulong>? MobileTradeOfferIDs) result = await trade.Source.ArchiWebHandler.SendTradeOffer(
					target.SteamID, trade.Give, trade.Receive, token, context.Config.Message, true, cancellationToken: context.CancellationToken
				).ConfigureAwait(false);

				if (result.Success) {
					HashSet<ulong>? allOfferIDs = result.TradeOfferIDs;
					if (result.MobileTradeOfferIDs != null) {
						allOfferIDs ??= new HashSet<ulong>();
						allOfferIDs.UnionWith(result.MobileTradeOfferIDs);
					}

					CommitCapacity(trade.Source.BotName, target.SteamID, allOfferIDs);
					context.Sent++;
					MarkPartnerSent(trade.Source.SteamID, target.SteamID);
					trackOffers(allOfferIDs);
					TrackSentOffer(trade.Source, target, trade.Give, trade.Receive, allOfferIDs, result.MobileTradeOfferIDs);
					UpdateViewsForTrade(context, trade);
					ASF.ArchiLogger.LogGenericInfo($"[{Name}] Sent {trade.Give.Count} card(s) from {trade.Source.BotName} to {target.Name}.");

					try {
						await ConfirmMobileOffers(trade.Source, result.MobileTradeOfferIDs, context.CancellationToken).ConfigureAwait(false);
					} catch (Exception e) when (e is not OperationCanceledException) {
						ASF.ArchiLogger.LogGenericWarning($"[{Name}] Mobile confirmation failed for {trade.Source.BotName}: {e.Message}");
					}
				} else {
					context.Failed++;
					RecordListingFailure(target.SteamID, target.Name, context.ScanId);
					ASF.ArchiLogger.LogGenericWarning($"[{Name}] Failed {trade.Source.BotName} -> {target.Name}.");
				}
			}
		} else {
			context.Failed++;
			if (!context.DryRun) {
				RecordListingFailure(target.SteamID, target.Name, context.ScanId);
			}

			ASF.ArchiLogger.LogGenericWarning($"[{Name}] No trade token for {target.Name}, skipping.");
		}

		if (context.Attempted < context.Config.MaxOffers && context.Config.DelayMs > 0) {
			await Task.Delay(context.Config.DelayMs, context.CancellationToken).ConfigureAwait(false);
		}
	}

	private static PendingTrade? BuildTradeForTarget(RunContext context, MatchTarget target, InventoryView targetView) {
		PendingTrade? best = null;

		foreach (Bot source in context.SourceBots) {
			if (target.LocalBot == source || !context.Views.TryGetValue(source.SteamID, out InventoryView? sourceView)) {
				continue;
			}

			if (!context.Capacities.TryGetValue(source.BotName, out BotCapacity? capacity) || capacity.Slots <= 0) {
				continue;
			}

			if (capacity.PartnerCounts.TryGetValue(target.SteamID, out int activeToPartner) && activeToPartner > 0) {
				continue;
			}

			var give = new List<Asset>();
			var receive = new List<Asset>();
			var localUsed = new HashSet<string>(StringComparer.Ordinal);

			foreach ((string groupKey, GroupView group) in sourceView.Groups) {
				if (give.Count >= context.Config.MaxCardsPerOffer) {
					break;
				}

				if (!targetView.Groups.TryGetValue(groupKey, out GroupView? targetGroup)) {
					continue;
				}

				if (target.AllowedTypes != null && !target.AllowedTypes.Contains(group.Type)) {
					continue;
				}

				foreach (Asset giveAsset in group.Surplus) {
					if (give.Count >= context.Config.MaxCardsPerOffer) {
						break;
					}

					string giveKey = InventoryView.AssetKey(giveAsset);
					if (context.UsedAssets.Contains(giveKey) || !localUsed.Add(giveKey)) {
						continue;
					}

					string giveClass = InventoryView.ClassKey(giveAsset);
					if (!target.MatchEverything && !targetGroup.NeededClasses.Contains(giveClass)) {
						continue;
					}

					Asset? receiveAsset = null;
					foreach (Asset candidate in targetGroup.Surplus) {
						string receiveKey = InventoryView.AssetKey(candidate);
						if (context.UsedAssets.Contains(receiveKey) || localUsed.Contains(receiveKey)) {
							continue;
						}

						string receiveClass = InventoryView.ClassKey(candidate);
						if (string.Equals(receiveClass, giveClass, StringComparison.Ordinal) || !group.NeededClasses.Contains(receiveClass)) {
							continue;
						}

						receiveAsset = candidate;

						break;
					}

					if (receiveAsset == null) {
						continue;
					}

					give.Add(giveAsset);
					receive.Add(receiveAsset);
					localUsed.Add(InventoryView.AssetKey(receiveAsset));
				}
			}

			if (give.Count == 0 || give.Count != receive.Count || !Trading.IsFairExchange(give, receive)) {
				continue;
			}

			if (best == null || give.Count > best.Give.Count) {
				best = new PendingTrade(source, target, give, receive);
			}
		}

		return best;
	}

	private static void UpdateViewsForTrade(RunContext context, PendingTrade trade) {
		List<ulong> givenIDs = trade.Give.Select(asset => asset.AssetID).ToList();
		List<ulong> receivedIDs = trade.Receive.Select(asset => asset.AssetID).ToList();

		if (context.Views.TryGetValue(trade.Source.SteamID, out InventoryView? sourceView)) {
			sourceView.ApplyTransfer(givenIDs, trade.Receive);
		}

		if (context.Views.TryGetValue(trade.Target.SteamID, out InventoryView? targetView)) {
			targetView.ApplyTransfer(receivedIDs, trade.Give);
		}

		foreach (Asset asset in trade.Give.Concat(trade.Receive)) {
			context.UsedAssets.Add(InventoryView.AssetKey(asset));
		}
	}

	private sealed class RunContext {
		internal RunContext(PluginConfig config, bool dryRun, CancellationToken cancellationToken) {
			Config = config;
			DryRun = dryRun;
			CancellationToken = cancellationToken;
			ScanId = Guid.NewGuid().ToString("N");
		}

		internal PluginConfig Config { get; }
		internal bool DryRun { get; }
		internal CancellationToken CancellationToken { get; }
		internal string ScanId { get; }
		internal HashSet<Bot> SourceBots { get; } = new();
		internal Dictionary<ulong, InventoryView> Views { get; } = new();
		internal Dictionary<string, BotCapacity> Capacities { get; } = new(StringComparer.Ordinal);
		internal HashSet<string> UsedAssets { get; } = new(StringComparer.Ordinal);
		internal HashSet<ulong> UsedTargets { get; } = new();
		internal int Attempted;
		internal int Sent;
		internal int Failed;
	}

	private async Task<string> CancelTrackedOffers(Bot bot, CancellationToken cancellationToken, string? scanID = null) {
		List<TrackedOffer> offers = GetTrackedOffers(bot.BotName);
		if (scanID != null) {
			offers = offers.Where(offer => string.Equals(offer.ScanID, scanID, StringComparison.Ordinal)).ToList();
		}

		if (offers.Count == 0) {
			return $"No offers are tracked for cancellation on {bot.BotName}.";
		}

		int cancelled = 0;

		foreach (TrackedOffer offer in offers) {
			cancellationToken.ThrowIfCancellationRequested();

			bool success;
			try {
				success = await bot.ArchiWebHandler.CancelTradeOffer(offer.OfferID, cancellationToken).ConfigureAwait(false);
			} catch (Exception e) when (e is not OperationCanceledException) {
				ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not cancel offer {offer.OfferID} for {bot.BotName}: {e.Message}");

				continue;
			}

			if (!success) {
				continue;
			}

			cancelled++;
			SentOffers.TryRemove(offer.OfferID, out _);
			UpdateTrackedOffers(bot.BotName, current => current.Where(currentOffer => currentOffer.OfferID != offer.OfferID).ToList());
			InvalidateCachedInventory(bot.SteamID);
			InvalidateCachedInventory(offer.PartnerSteamID);
			SaveBotState(bot);
		}

		return $"Cancelled {cancelled} of {offers.Count} offers tracked for {bot.BotName}.";
	}

	private async Task CancelTrackedOffersForSources(IEnumerable<Bot> sources, string scanID) {
		foreach (Bot source in sources) {
			try {
				string result = await CancelTrackedOffers(source, CancellationToken.None, scanID).ConfigureAwait(false);
				source.ArchiLogger.LogGenericInfo($"[{Name}] Stop cleanup: {result}");
			} catch (Exception e) {
				source.ArchiLogger.LogGenericWarning($"[{Name}] Stop cleanup failed for {source.BotName}: {e.Message}");
			}
		}
	}

	private async Task<string?> ResolveTradeToken(PendingTrade trade, CancellationToken cancellationToken) {
		string? token = trade.Target.Token;
		if (trade.Target.LocalBot == null) {
			return token;
		}

		try {
			token = await trade.Target.LocalBot.ArchiHandler.GetTradeToken(cancellationToken).ConfigureAwait(false);
		} catch (Exception e) when (e is not OperationCanceledException) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not fetch a trade token for {trade.Target.Name}: {e.Message}");
		}

		if (string.IsNullOrEmpty(token)) {
			token = trade.Target.LocalBot.BotConfig.SteamTradeToken;
		}

		return token;
	}

	private static void trackOffers(HashSet<ulong>? tradeOfferIDs) {
		if (tradeOfferIDs == null) {
			return;
		}

		foreach (ulong offerID in tradeOfferIDs) {
			SentOffers.TryAdd(offerID, 0);
		}
	}

	private async Task<List<Asset>?> GetOwnInventory(Bot bot, Func<Asset, bool>? extraFilter, CancellationToken cancellationToken) {
		if (extraFilter == null) {
			List<Asset>? cached = GetCachedInventory(bot.SteamID);
			if (cached != null) {
				return cached;
			}
		}

		Func<Asset, bool> filter = asset => asset.Tradable && asset.Type is EAssetType.TradingCard or EAssetType.FoilTradingCard && (Config.AppIDs.Count == 0 || Config.AppIDs.Contains(asset.RealAppID)) && (extraFilter == null || extraFilter(asset));
		(HashSet<Asset>? Result, string Message) inventory = await bot.Actions.GetInventory(Asset.SteamAppID, Asset.SteamCommunityContextID, filter, cancellationToken: cancellationToken).ConfigureAwait(false);
		List<Asset>? result = inventory.Result?.ToList();

		if (result != null && extraFilter == null) {
			CacheInventory(bot.SteamID, result);
		}

		return result;
	}

	private async Task<List<Asset>?> GetForeignInventory(Bot bot, ulong steamID, CancellationToken cancellationToken) {
		List<Asset>? cached = GetCachedInventory(steamID);
		if (cached != null) {
			return cached;
		}

		var result = new List<Asset>();

		try {
			await foreach (Asset asset in bot.ArchiWebHandler.GetInventoryAsync(steamID, cancellationToken: cancellationToken)) {
				if (asset.Tradable && asset.Type is EAssetType.TradingCard or EAssetType.FoilTradingCard && (Config.AppIDs.Count == 0 || Config.AppIDs.Contains(asset.RealAppID))) {
					result.Add(asset);
				}
			}
		} catch (Exception e) when (e is not OperationCanceledException) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Inventory read failed for {steamID} ({e.GetType().Name}): {e.Message}");

			return null;
		}

		CacheInventory(steamID, result);

		return result;
	}

	private async Task<List<Asset>?> GetListingInventory(Bot bot, ulong steamID, CancellationToken cancellationToken) => await GetForeignInventory(bot, steamID, cancellationToken).ConfigureAwait(false);

	private static List<ulong> GetFriendIDs(Bot bot) {
		var result = new List<ulong>();
		if (!bot.IsConnectedAndLoggedOn) {
			return result;
		}

		try {
			object friends = bot.SteamFriends;
			Type type = friends.GetType();
			MethodInfo? countMethod = type.GetMethods().FirstOrDefault(method => method.Name == "GetFriendCount");
			MethodInfo? byIndexMethod = type.GetMethods().FirstOrDefault(method => method.Name == "GetFriendByIndex");

			if (countMethod == null || byIndexMethod == null) {
				ASF.ArchiLogger.LogGenericWarning($"[{nameof(BulkMatchPlugin)}] Friend enumeration is unsupported on this ASF build (trimmed SteamKit2); MatchFriends requires generic ASF.");

				return result;
			}

			ParameterInfo[] countParameters = countMethod.GetParameters();
			object?[] countArgs = countParameters.Length == 0
				? Array.Empty<object?>()
				: new object?[] { Enum.Parse(countParameters[0].ParameterType, "Immediate") };

			int count = Convert.ToInt32(countMethod.Invoke(friends, countArgs));
			ParameterInfo[] indexParameters = byIndexMethod.GetParameters();
			object? immediate = indexParameters.Length > 1 ? Enum.Parse(indexParameters[1].ParameterType, "Immediate") : null;

			for (int i = 0; i < count; i++) {
				object?[] indexArgs = immediate == null ? new object?[] { i } : new object?[] { i, immediate };
				object? friend = byIndexMethod.Invoke(friends, indexArgs);
				MethodInfo? convert = friend?.GetType().GetMethod("ConvertToUInt64", Type.EmptyTypes);
				if (friend != null && convert != null) {
					result.Add((ulong) convert.Invoke(friend, null)!);
				}
			}
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericWarning($"[{nameof(BulkMatchPlugin)}] Friend enumeration failed for {bot.BotName}: {e.GetType().Name}: {e.Message}");
		}

		return result;
	}

	private async Task<List<ListingBot>?> GetListing(Bot bot, CancellationToken cancellationToken) {
		try {
			using var client = new HttpClient();
			using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(TimeSpan.FromSeconds(30));
			using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ListingURL));
			using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode) {
				ASF.ArchiLogger.LogGenericWarning($"[{Name}] Listing fetch returned HTTP {(int) response.StatusCode}.");

				return null;
			}

			string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
			using JsonDocument document = JsonDocument.Parse(body);
			if (!document.RootElement.TryGetProperty("Result", out JsonElement result) || result.ValueKind != JsonValueKind.Array) {
				return null;
			}

			var bots = new List<ListingBot>();

			foreach (JsonElement item in result.EnumerateArray()) {
				if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("SteamID", out JsonElement id) || !id.TryGetUInt64(out ulong steamID) || steamID == 0) {
					continue;
				}

				var entry = new ListingBot { SteamID = steamID };

				if (item.TryGetProperty("TradeToken", out JsonElement token) && token.ValueKind == JsonValueKind.String) {
					entry.TradeToken = token.GetString();
				}

				if (item.TryGetProperty("Nickname", out JsonElement nickname) && nickname.ValueKind == JsonValueKind.String) {
					entry.Nickname = nickname.GetString();
				}

				if (item.TryGetProperty("MatchEverything", out JsonElement matchEverything) && matchEverything.ValueKind is JsonValueKind.True or JsonValueKind.False) {
					entry.MatchEverything = matchEverything.GetBoolean();
				}

				if (item.TryGetProperty("MaxTradeHoldDuration", out JsonElement hold) && hold.TryGetByte(out byte maxTradeHold)) {
					entry.MaxTradeHoldDuration = maxTradeHold;
				}

				if (item.TryGetProperty("MatchableTypes", out JsonElement types) && types.ValueKind == JsonValueKind.Array) {
					var parsedTypes = new List<byte>();
					foreach (JsonElement type in types.EnumerateArray()) {
						if (type.TryGetByte(out byte value)) {
							parsedTypes.Add(value);
						}
					}

					entry.MatchableTypes = parsedTypes;
				}

				bots.Add(entry);
			}

			return bots;
		} catch (Exception e) when (e is not OperationCanceledException) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Listing fetch failed ({e.GetType().Name}): {e.Message}");

			return null;
		}
	}

	private sealed record AutomationEntry(CancellationTokenSource Cts, int IntervalMinutes, bool DryRun, bool RunImmediately, Bot Bot, JsonElement? BotConfig);

	private sealed record MatchTarget(string Name, ulong SteamID, string? Token, HashSet<EAssetType>? AllowedTypes, Bot? LocalBot, bool MatchEverything = false);

	private sealed record PendingTrade(Bot Source, MatchTarget Target, List<Asset> Give, List<Asset> Receive);

	private sealed class ListingBot {
		public ulong SteamID { get; set; }
		public string? TradeToken { get; set; }
		public string? Nickname { get; set; }
		public List<byte>? MatchableTypes { get; set; }
		public bool MatchEverything { get; set; }
		public byte? MaxTradeHoldDuration { get; set; }
	}

	private sealed class BotAutomationConfig {
		internal BotAutomationConfig() { }

		internal BotAutomationConfig(int intervalMinutes) {
			IntervalMinutes = intervalMinutes;
		}

		internal static BotAutomationConfig Parse(JsonElement element, BotAutomationConfig? fallback) {
			var result = new BotAutomationConfig {
				Enabled = fallback?.Enabled ?? true,
				IntervalMinutes = fallback?.IntervalMinutes ?? 30,
				DryRun = fallback?.DryRun ?? false,
				RunImmediately = fallback?.RunImmediately ?? false,
			};

			if (element.TryGetProperty("Enabled", out JsonElement enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False) {
				result.Enabled = enabled.GetBoolean();
			}

			if (element.TryGetProperty("IntervalMinutes", out JsonElement interval) && interval.TryGetInt32(out int minutes) && minutes is >= 1 and <= 1440) {
				result.IntervalMinutes = minutes;
			}

			if (element.TryGetProperty("DryRun", out JsonElement dryRun) && dryRun.ValueKind is JsonValueKind.True or JsonValueKind.False) {
				result.DryRun = dryRun.GetBoolean();
			}

			if (element.TryGetProperty("RunImmediately", out JsonElement runImmediately) && runImmediately.ValueKind is JsonValueKind.True or JsonValueKind.False) {
				result.RunImmediately = runImmediately.GetBoolean();
			}

			return result;
		}

		internal bool Enabled { get; private set; } = true;
		internal int IntervalMinutes { get; private set; } = 30;
		internal bool DryRun { get; private set; }
		internal bool RunImmediately { get; private set; }
	}

	private sealed class PluginConfig {
		internal PluginConfig() { }

		internal PluginConfig(JsonElement element) {
			if (element.TryGetProperty("Enabled", out JsonElement enabled) && enabled.ValueKind == JsonValueKind.False) {
				Enabled = false;
			}

			if (element.TryGetProperty("MatchListing", out JsonElement matchListing) && matchListing.ValueKind == JsonValueKind.False) {
				MatchListing = false;
			}

			if (element.TryGetProperty("MatchFriends", out JsonElement matchFriends) && matchFriends.ValueKind == JsonValueKind.True) {
				MatchFriends = true;
			}

			if (element.TryGetProperty("MatchOwnBots", out JsonElement matchOwnBots) && matchOwnBots.ValueKind == JsonValueKind.False) {
				MatchOwnBots = false;
			}

			if (element.TryGetProperty("CancelOnStop", out JsonElement cancelOnStop) && cancelOnStop.ValueKind == JsonValueKind.True) {
				CancelOnStop = true;
			}

			ReadInt(element, "DelayMs", value => DelayMs = Math.Clamp(value, 0, 60_000));
			ReadInt(element, "ScanDelayMs", value => ScanDelayMs = Math.Clamp(value, 0, 60_000));
			ReadInt(element, "MaxOffers", value => MaxOffers = Math.Clamp(value, 0, 1000));
			ReadInt(element, "MaxCardsPerOffer", value => MaxCardsPerOffer = Math.Clamp(value, 1, 127));
			ReadInt(element, "MaxListingBots", value => MaxListingBots = Math.Clamp(value, 0, 500));
			ReadInt(element, "MaxTradeHold", value => MaxTradeHold = Math.Clamp(value, 0, 255));
			ReadInt(element, "CacheMinutes", value => CacheMinutes = Math.Clamp(value, 0, 1440));
			ReadInt(element, "MaxErrors", value => MaxErrors = Math.Clamp(value, 1, 100));
			ReadInt(element, "OfferCheckIntervalMinutes", value => OfferCheckIntervalMinutes = Math.Clamp(value, 1, 1440));
			ReadInt(element, "OfferExpiryHours", value => OfferExpiryHours = Math.Clamp(value, 1, 8760));
			ReadInt(element, "DeclineThreshold", value => DeclineThreshold = Math.Clamp(value, 1, 100));
			ReadInt(element, "AutoBlacklistExpireHours", value => AutoBlacklistExpireHours = Math.Clamp(value, 0, 8760));
			ReadInt(element, "InventoryCacheMinutes", value => InventoryCacheMinutes = Math.Clamp(value, 1, 1440));
			ReadInt(element, "MaxActiveOffers", value => MaxActiveOffers = Math.Clamp(value, 1, 29));
			ReadInt(element, "MaxOffersPerPartner", value => MaxOffersPerPartner = Math.Clamp(value, 1, 4));
			ReadInt(element, "PartnerCooldownHours", value => PartnerCooldownHours = Math.Clamp(value, 1, 8760));
			ReadInt(element, "AutoIntervalMinutes", value => DefaultAutoIntervalMinutes = Math.Clamp(value, 1, 1440));

			if (element.TryGetProperty("AutoBlacklist", out JsonElement autoBlacklist) && autoBlacklist.ValueKind is JsonValueKind.True or JsonValueKind.False) {
				AutoBlacklistEnabled = autoBlacklist.GetBoolean();
			}

			if (element.TryGetProperty("AutoBots", out JsonElement autoBots) && autoBots.ValueKind == JsonValueKind.Object) {
				foreach (JsonProperty property in autoBots.EnumerateObject()) {
					if (property.Value.ValueKind == JsonValueKind.Object) {
						AutoBots[property.Name] = BotAutomationConfig.Parse(property.Value, new BotAutomationConfig(DefaultAutoIntervalMinutes));
					} else if (property.Value.ValueKind == JsonValueKind.True) {
						AutoBots[property.Name] = new BotAutomationConfig(DefaultAutoIntervalMinutes);
					}
				}
			}

			if (element.TryGetProperty("Message", out JsonElement message) && message.ValueKind == JsonValueKind.String) {
				Message = message.GetString();
			}

			if (element.TryGetProperty("AppIDs", out JsonElement appIDs) && appIDs.ValueKind == JsonValueKind.Array) {
				foreach (JsonElement appID in appIDs.EnumerateArray()) {
					if (appID.TryGetUInt32(out uint value)) {
						AppIDs.Add(value);
					}
				}
			}

			if (element.TryGetProperty("Blacklist", out JsonElement blacklist) && blacklist.ValueKind == JsonValueKind.Array) {
				foreach (JsonElement steamID in blacklist.EnumerateArray()) {
					if (steamID.TryGetUInt64(out ulong value)) {
						Blacklist.Add(value);
					}
				}
			}
		}

		private static void ReadInt(JsonElement element, string name, Action<int> assign) {
			if (element.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int number) && number >= 0) {
				assign(number);
			}
		}

		internal bool Enabled { get; private set; } = true;
		internal bool MatchListing { get; private set; } = true;
		internal bool MatchFriends { get; private set; }
		internal bool MatchOwnBots { get; private set; } = true;
		internal bool CancelOnStop { get; private set; }
		internal int DelayMs { get; private set; } = 5000;
		internal int ScanDelayMs { get; private set; } = 1500;
		internal int MaxOffers { get; private set; } = 50;
		internal int MaxCardsPerOffer { get; private set; } = 25;
		internal int MaxListingBots { get; private set; } = 50;
		internal int MaxTradeHold { get; private set; } = 15;
		internal int CacheMinutes { get; private set; } = 10;
		internal int MaxErrors { get; private set; } = 3;
		internal int OfferCheckIntervalMinutes { get; private set; } = 5;
		internal int OfferExpiryHours { get; private set; } = 24;
		internal int DeclineThreshold { get; private set; } = 3;
		internal int AutoBlacklistExpireHours { get; private set; }
		internal int InventoryCacheMinutes { get; private set; } = 30;
		internal int MaxActiveOffers { get; private set; } = 29;
		internal int MaxOffersPerPartner { get; private set; } = 4;
		internal int PartnerCooldownHours { get; private set; } = 6;
		internal bool AutoBlacklistEnabled { get; private set; } = true;
		internal string? Message { get; private set; } = "ASF BulkMatch";
		internal HashSet<uint> AppIDs { get; } = new();
		internal HashSet<ulong> Blacklist { get; } = new();
		internal Dictionary<string, BotAutomationConfig> AutoBots { get; } = new(StringComparer.OrdinalIgnoreCase);
		internal int DefaultAutoIntervalMinutes { get; private set; } = 30;
	}
}
