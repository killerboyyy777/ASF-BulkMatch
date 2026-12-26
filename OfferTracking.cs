using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ArchiSteamFarm.Core;
using ArchiSteamFarm.Plugins.Interfaces;
using ArchiSteamFarm.Steam;
using ArchiSteamFarm.Steam.Data;
using ArchiSteamFarm.Steam.Exchange;
using SteamKit2;

namespace ASFBulkMatch;

internal sealed partial class BulkMatchPlugin : IBotTradeOfferResults {
	private const string OffersStorageKey = "ASFBulkMatch-SentOffers";
	private const string BlacklistStorageKey = "ASFBulkMatch-Blacklist";
	private static readonly TimeSpan MissingOfferGracePeriod = TimeSpan.FromMinutes(30);

	private static readonly ConcurrentDictionary<string, List<TrackedOffer>> TrackedOffers = new();
	private static readonly ConcurrentDictionary<ulong, BlacklistEntry> AutoBlacklist = new();
	private static readonly ConcurrentDictionary<string, DateTime> RecentPartners = new();
	private static readonly ConcurrentDictionary<ulong, CachedInventory> Inventories = new();
	private static readonly ConcurrentDictionary<ulong, HashSet<ulong>> ReservedAssets = new();
	private static readonly ConcurrentDictionary<ulong, (string BotName, TrackedOffer Offer)> ActiveTrackedOffers = new();
	private static readonly ConcurrentDictionary<string, BotCapacity> BotCapacities = new(StringComparer.Ordinal);
	private static readonly object TrackedOffersLock = new();
	private static readonly object BlacklistLock = new();
	private static readonly object InventoriesLock = new();
	private static readonly object CapacityLock = new();
	private static readonly object StateSaveLock = new();
	private static readonly object OfferMonitorLock = new();
	private static CancellationTokenSource? OfferMonitorCts;

	public Task OnBotTradeOfferResults(Bot bot, IReadOnlyCollection<ParseTradeResult> tradeResults, CancellationToken cancellationToken = default) {
		foreach (ParseTradeResult result in tradeResults.Where(result => result.Result == ETradeResult.Accepted && result.Confirmed)) {
			ApplyAcceptedTransfer(bot.SteamID, 0, result.ItemsToGive, result.ItemsToReceive);
		}

		return Task.CompletedTask;
	}

	internal void LoadBotState(Bot bot) {
		try {
			JsonElement stored = bot.BotDatabase.LoadFromJsonStorage(OffersStorageKey);
			if (stored.ValueKind == JsonValueKind.Array) {
				var offers = new List<TrackedOffer>();

				foreach (JsonElement item in stored.EnumerateArray()) {
					if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("OfferID", out JsonElement idElement) || !idElement.TryGetUInt64(out ulong offerID) || offerID == 0) {
						continue;
					}

					DateTime.TryParse(ReadString(item, "SentAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime sentAt);

					offers.Add(new TrackedOffer {
						OfferID = offerID,
						PartnerSteamID = ReadUInt64(item, "PartnerSteamID"),
						PartnerName = ReadString(item, "PartnerName") ?? "",
						IsListing = item.TryGetProperty("IsListing", out JsonElement listing) && listing.ValueKind == JsonValueKind.True,
						IsMobile = item.TryGetProperty("IsMobile", out JsonElement mobile) && mobile.ValueKind == JsonValueKind.True,
						ScanID = ReadString(item, "ScanID") ?? "",
						SentAt = sentAt,
						GivenAssetIDs = ReadIDList(item, "GivenAssetIDs"),
						ReceivedAssetIDs = ReadIDList(item, "ReceivedAssetIDs"),
					});
				}

				lock (TrackedOffersLock) {
					if (!TrackedOffers.TryGetValue(bot.BotName, out List<TrackedOffer>? existing)) {
						TrackedOffers[bot.BotName] = offers;
					} else {
						HashSet<ulong> known = existing.Select(offer => offer.OfferID).ToHashSet();
						foreach (TrackedOffer offer in offers) {
							if (known.Add(offer.OfferID)) {
								existing.Add(offer);
							}
						}
					}
				}

				foreach (TrackedOffer offer in offers) {
					ReserveAssetIDs(bot.SteamID, offer.GivenAssetIDs);
					ReserveAssetIDs(offer.PartnerSteamID, offer.ReceivedAssetIDs);
					ActiveTrackedOffers.TryAdd(offer.OfferID, (bot.BotName, offer));
					RecentPartners[$"{bot.SteamID}:{offer.PartnerSteamID}"] = offer.SentAt;
				}
			}

			JsonElement blacklist = bot.BotDatabase.LoadFromJsonStorage(BlacklistStorageKey);
			if (blacklist.ValueKind == JsonValueKind.Array) {
				foreach (JsonElement entry in blacklist.EnumerateArray()) {
					if (entry.ValueKind == JsonValueKind.Object) {
						ulong steamID = ReadUInt64(entry, "SteamID");
						if (steamID == 0) {
							continue;
						}

						DateTime.TryParse(ReadString(entry, "BlacklistedAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime whenBlacklisted);

						MergeBlacklistEntry(steamID, new BlacklistEntry {
							Count = entry.TryGetProperty("Count", out JsonElement count) && count.TryGetInt32(out int value) ? value : 0,
							LastStrikeScan = ReadString(entry, "LastStrikeScan") ?? "",
							BlacklistedAt = whenBlacklisted,
						});
					} else if (entry.TryGetUInt64(out ulong legacyID)) {
						MergeBlacklistEntry(legacyID, new BlacklistEntry { Count = Config.DeclineThreshold, BlacklistedAt = DateTime.UtcNow });
					}
				}
			}
		} catch (Exception e) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not load tracked offers for {bot.BotName}: {e.Message}");
		}
	}

	internal static int GetTrackedOfferCount() {
		lock (TrackedOffersLock) {
			return TrackedOffers.Values.Sum(offers => offers.Count);
		}
	}

	internal void StartOfferMonitor() {
		CancellationToken token;
		lock (OfferMonitorLock) {
			if (OfferMonitorCts != null) {
				return;
			}

			OfferMonitorCts = new CancellationTokenSource();
			token = OfferMonitorCts.Token;
		}

		_ = Task.Run(() => OfferMonitor(token), CancellationToken.None);
	}

	internal async Task ConfirmMobileOffers(Bot bot, IReadOnlyCollection<ulong>? mobileOfferIDs, CancellationToken cancellationToken) {
		if (mobileOfferIDs == null || mobileOfferIDs.Count == 0) {
			return;
		}

		(bool Success, IReadOnlyCollection<Confirmation>? HandledConfirmations, string Message) result = await bot.Actions.HandleTwoFactorAuthenticationConfirmations(true, EMobileConfirmationType.Trade, mobileOfferIDs, true, cancellationToken).ConfigureAwait(false);

		var confirmed = result.HandledConfirmations?.Select(confirmation => confirmation.CreatorID).ToHashSet() ?? new HashSet<ulong>();

		if (result.Success) {
			confirmed.UnionWith(mobileOfferIDs);
			ASF.ArchiLogger.LogGenericInfo($"[{Name}] Confirmed {confirmed.Count} mobile trade confirmation(s) for {bot.BotName}.");
		} else if (confirmed.Count > 0) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Confirmed {confirmed.Count} mobile trade confirmation(s) for {bot.BotName}, but not all: {result.Message}");
		} else {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not confirm mobile trades for {bot.BotName}: {result.Message}");
		}

		if (confirmed.Count == 0) {
			return;
		}

		UpdateTrackedOffers(bot.BotName, offers => {
			foreach (TrackedOffer offer in offers) {
				if (confirmed.Contains(offer.OfferID)) {
					offer.IsMobile = false;
				}
			}

			return offers;
		});
		SaveBotState(bot);
	}

	internal void RecordListingFailure(ulong partnerSteamID, string partnerName, string scanID) {
		if (!partnerName.StartsWith("listing:", StringComparison.Ordinal)) {
			return;
		}

		RecordStrike(partnerSteamID, partnerName, scanID);
	}

	internal bool IsBlacklisted(ulong steamID) {
		if (Config.Blacklist.Contains(steamID)) {
			return true;
		}

		lock (BlacklistLock) {
			if (!AutoBlacklist.TryGetValue(steamID, out BlacklistEntry? entry) || entry.BlacklistedAt == default) {
				return false;
			}

			if (Config.AutoBlacklistExpireHours <= 0 || DateTime.UtcNow - entry.BlacklistedAt <= TimeSpan.FromHours(Config.AutoBlacklistExpireHours)) {
				return true;
			}

			AutoBlacklist.TryRemove(steamID, out _);
		}

		SaveBlacklist();

		return false;
	}

	internal bool IsPartnerCoolingDown(ulong sourceSteamID, ulong targetSteamID) => RecentPartners.TryGetValue($"{sourceSteamID}:{targetSteamID}", out DateTime sentAt) && DateTime.UtcNow - sentAt < TimeSpan.FromHours(Config.PartnerCooldownHours);

	internal void MarkPartnerSent(ulong sourceSteamID, ulong targetSteamID) => RecentPartners[$"{sourceSteamID}:{targetSteamID}"] = DateTime.UtcNow;

	internal List<Asset>? GetCachedInventory(ulong steamID) {
		lock (InventoriesLock) {
			if (!Inventories.TryGetValue(steamID, out CachedInventory? cached) || DateTime.UtcNow - cached.At >= TimeSpan.FromMinutes(Config.InventoryCacheMinutes)) {
				return null;
			}

			HashSet<ulong> reserved = GetReservedAssetIDsUnsafe(steamID);

			return cached.Cards.Where(asset => !reserved.Contains(asset.AssetID) && IsMatchableAsset(asset)).ToList();
		}
	}

	internal HashSet<ulong> GetReservedAssetIDs(ulong steamID) {
		lock (InventoriesLock) {
			return GetReservedAssetIDsUnsafe(steamID);
		}
	}

	private static HashSet<ulong> GetReservedAssetIDsUnsafe(ulong steamID) => ReservedAssets.TryGetValue(steamID, out HashSet<ulong>? ids) ? new HashSet<ulong>(ids) : new HashSet<ulong>();

	private static void ReserveAssetIDs(ulong steamID, IEnumerable<ulong> assetIDs) {
		lock (InventoriesLock) {
			if (!ReservedAssets.TryGetValue(steamID, out HashSet<ulong>? ids)) {
				ids = new HashSet<ulong>();
				ReservedAssets[steamID] = ids;
			}

			foreach (ulong assetID in assetIDs) {
				ids.Add(assetID);
			}
		}
	}

	private static void UnreserveAssetIDs(ulong steamID, IEnumerable<ulong> assetIDs) {
		lock (InventoriesLock) {
			if (!ReservedAssets.TryGetValue(steamID, out HashSet<ulong>? ids)) {
				return;
			}

			foreach (ulong assetID in assetIDs) {
				ids.Remove(assetID);
			}

			if (ids.Count == 0) {
				ReservedAssets.TryRemove(steamID, out _);
			}
		}
	}

	private bool IsMatchableAsset(Asset asset) => asset.Tradable && asset.Type is EAssetType.TradingCard or EAssetType.FoilTradingCard && (Config.AppIDs.Count == 0 || Config.AppIDs.Contains(asset.RealAppID));

	internal void CacheInventory(ulong steamID, List<Asset> cards) {
		lock (InventoriesLock) {
			Inventories[steamID] = new CachedInventory(DateTime.UtcNow, cards);
		}
	}

	internal async Task<BotCapacity> SyncCapacity(Bot bot, CancellationToken cancellationToken) {
		HashSet<TradeOffer>? offers = await bot.ArchiWebHandler.GetTradeOffers(true, false, true, false, cancellationToken).ConfigureAwait(false);
		if (offers == null) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not read sent offers for {bot.BotName}; skipping this bot.");

			return new BotCapacity();
		}

		List<TradeOffer> active = offers.Where(offer => offer.State is ETradeOfferState.Active or ETradeOfferState.CreatedNeedsConfirmation).ToList();
		var capacity = new BotCapacity { Slots = Math.Max(0, Config.MaxActiveOffers - active.Count) };

		foreach (TradeOffer offer in active) {
			capacity.PartnerCounts[offer.OtherSteamID64] = capacity.PartnerCounts.TryGetValue(offer.OtherSteamID64, out int count) ? count + 1 : 1;
			capacity.ActiveOfferIDs.Add(offer.TradeOfferID);
		}

		lock (CapacityLock) {
			BotCapacities[bot.BotName] = capacity;
		}

		return capacity;
	}

	internal void CommitCapacity(string botName, ulong partnerSteamID, IEnumerable<ulong>? offerIDs) {
		lock (CapacityLock) {
			if (!BotCapacities.TryGetValue(botName, out BotCapacity? capacity)) {
				return;
			}

			capacity.Slots = Math.Max(0, capacity.Slots - 1);
			capacity.PartnerCounts[partnerSteamID] = capacity.PartnerCounts.TryGetValue(partnerSteamID, out int count) ? count + 1 : 1;

			if (offerIDs != null) {
				foreach (ulong offerID in offerIDs) {
					capacity.ActiveOfferIDs.Add(offerID);
				}
			}
		}
	}

	private void ReleaseCapacity(string botName, ulong partnerSteamID, ulong offerID) {
		lock (CapacityLock) {
			if (!BotCapacities.TryGetValue(botName, out BotCapacity? capacity)) {
				return;
			}

			if (offerID != 0 && !capacity.ActiveOfferIDs.Remove(offerID)) {
				return;
			}

			capacity.Slots = Math.Min(Config.MaxActiveOffers, capacity.Slots + 1);

			if (capacity.PartnerCounts.TryGetValue(partnerSteamID, out int count)) {
				if (count <= 1) {
					capacity.PartnerCounts.Remove(partnerSteamID);
				} else {
					capacity.PartnerCounts[partnerSteamID] = count - 1;
				}
			}
		}
	}

	private async Task OfferMonitor(CancellationToken cancellationToken) {
		while (!cancellationToken.IsCancellationRequested) {
			try {
				PruneCaches();
				await Task.Delay(TimeSpan.FromMinutes(Config.OfferCheckIntervalMinutes), cancellationToken).ConfigureAwait(false);
				await ReconcileOffers(cancellationToken).ConfigureAwait(false);
			} catch (OperationCanceledException) {
				break;
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericWarning($"[{Name}] Offer monitor error: {e.Message}");
			}
		}
	}

	private void PruneCaches() {
		foreach (string key in RecentPartners.Keys.ToList()) {
			if (RecentPartners.TryGetValue(key, out DateTime sentAt) && DateTime.UtcNow - sentAt > TimeSpan.FromHours(Config.PartnerCooldownHours)) {
				RecentPartners.TryRemove(key, out _);
			}
		}

		lock (InventoriesLock) {
			foreach (ulong steamID in Inventories.Keys.ToList()) {
				if (Inventories.TryGetValue(steamID, out CachedInventory? cached) && DateTime.UtcNow - cached.At > TimeSpan.FromMinutes(Config.InventoryCacheMinutes)) {
					Inventories.TryRemove(steamID, out _);
				}
			}
		}
	}

	private async Task ReconcileOffers(CancellationToken cancellationToken) {
		foreach (string botName in GetTrackedBotNames()) {
			Bot? bot = Bot.BotsReadOnly?.Values.FirstOrDefault(candidate => candidate.BotName == botName);
			List<TrackedOffer> snapshot = GetTrackedOffers(botName);

			if (bot == null || snapshot.Count == 0) {
				continue;
			}

			HashSet<TradeOffer>? current;
			try {
				current = await bot.ArchiWebHandler.GetTradeOffers(null, false, true, true, cancellationToken).ConfigureAwait(false);
			} catch (Exception e) when (e is not OperationCanceledException) {
				ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not reconcile sent offers for {bot.BotName}: {e.GetType().Name}: {e.Message}");

				continue;
			}

			if (current == null) {
				continue;
			}

			var removed = new HashSet<ulong>();
			var mobileCleared = new HashSet<ulong>();
			var mobileOffers = new List<ulong>();

			foreach (TrackedOffer tracked in snapshot) {
				TradeOffer? offer = current.FirstOrDefault(candidate => candidate.TradeOfferID == tracked.OfferID);
				if (offer == null) {
					if (DateTime.UtcNow - tracked.SentAt <= MissingOfferGracePeriod) {
						continue;
					}

					removed.Add(tracked.OfferID);
					ReleaseOfferState(tracked.OfferID, botName, bot.SteamID, tracked.PartnerSteamID, null, null, false);

					continue;
				}

				switch (offer.State) {
					case ETradeOfferState.Accepted:
						ReleaseOfferState(tracked.OfferID, botName, bot.SteamID, tracked.PartnerSteamID, offer.ItemsToGiveReadOnly, offer.ItemsToReceiveReadOnly, true);
						removed.Add(tracked.OfferID);
						break;
					case ETradeOfferState.Declined:
						if (tracked.IsListing) {
							RecordStrike(tracked.PartnerSteamID, tracked.PartnerName, tracked.ScanID);
						}

						ReleaseOfferState(tracked.OfferID, botName, bot.SteamID, tracked.PartnerSteamID, null, null, false);
						removed.Add(tracked.OfferID);
						break;
					case ETradeOfferState.Canceled:
					case ETradeOfferState.Countered:
					case ETradeOfferState.Expired:
					case ETradeOfferState.Invalid:
					case ETradeOfferState.InvalidItems:
					case ETradeOfferState.Reverted:
					case ETradeOfferState.CanceledBySecondFactor:
						ReleaseOfferState(tracked.OfferID, botName, bot.SteamID, tracked.PartnerSteamID, null, null, false);
						removed.Add(tracked.OfferID);
						break;
					case ETradeOfferState.Active:
					case ETradeOfferState.CreatedNeedsConfirmation:
					case ETradeOfferState.InEscrow:
						if (DateTime.UtcNow - tracked.SentAt > TimeSpan.FromHours(Config.OfferExpiryHours) || IsBlacklisted(tracked.PartnerSteamID)) {
							bool cancelled;
							try {
								cancelled = await bot.ArchiWebHandler.CancelTradeOffer(tracked.OfferID, cancellationToken).ConfigureAwait(false);
							} catch (Exception e) when (e is not OperationCanceledException) {
								ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not cancel stale offer {tracked.OfferID} for {bot.BotName}: {e.GetType().Name}: {e.Message}");

								break;
							}

							if (cancelled) {
								ASF.ArchiLogger.LogGenericInfo($"[{Name}] Cancelled stale offer {tracked.OfferID} to {tracked.PartnerName}.");
								ReleaseOfferState(tracked.OfferID, botName, bot.SteamID, tracked.PartnerSteamID, null, null, false);
								removed.Add(tracked.OfferID);
								break;
							}
						}

						if (tracked.IsMobile) {
							if (offer.State == ETradeOfferState.CreatedNeedsConfirmation) {
								mobileOffers.Add(tracked.OfferID);
							} else {
								mobileCleared.Add(tracked.OfferID);
							}
						}

						break;
				}
			}

			if (mobileOffers.Count > 0) {
				await ConfirmMobileOffers(bot, mobileOffers, cancellationToken).ConfigureAwait(false);
			}

			if (removed.Count > 0 || mobileCleared.Count > 0) {
				UpdateTrackedOffers(botName, offers => {
					var remainingOffers = new List<TrackedOffer>(offers.Count);
					foreach (TrackedOffer offer in offers) {
						if (removed.Contains(offer.OfferID)) {
							continue;
						}

						if (mobileCleared.Contains(offer.OfferID)) {
							offer.IsMobile = false;
						}

						remainingOffers.Add(offer);
					}

					return remainingOffers;
				});

				foreach (ulong offerID in removed) {
					SentOffers.TryRemove(offerID, out _);
				}

				SaveBotState(bot);
			}
		}
	}

	private void RecordStrike(ulong partnerSteamID, string partnerName, string scanID) {
		if (!Config.AutoBlacklistEnabled || string.IsNullOrEmpty(scanID)) {
			return;
		}

		bool blacklisted = false;
		bool changed = false;
		int count = 0;

		lock (BlacklistLock) {
			BlacklistEntry entry = AutoBlacklist.GetOrAdd(partnerSteamID, _ => new BlacklistEntry());

			// One strike per partner per scan, so a batch of failed offers in the same scan counts once.
			if (string.Equals(entry.LastStrikeScan, scanID, StringComparison.Ordinal) || entry.BlacklistedAt != default) {
				return;
			}

			entry.LastStrikeScan = scanID;
			entry.Count++;
			count = entry.Count;
			changed = true;

			if (count < Config.DeclineThreshold) {
				ASF.ArchiLogger.LogGenericWarning($"[{Name}] {partnerName} failed in scan {scanID} ({count}/{Config.DeclineThreshold}).");
			} else {
				entry.BlacklistedAt = DateTime.UtcNow;
				blacklisted = true;
			}
		}

		if (blacklisted) {
			ASF.ArchiLogger.LogGenericWarning($"[{Name}] Blacklisting {partnerName} ({partnerSteamID}) after {count} failed scans.");
		}

		if (changed) {
			SaveBlacklist();
		}
	}

	private void ReleaseOfferState(ulong offerID, string botName, ulong sourceSteamID, ulong partnerSteamID, IReadOnlyCollection<Asset>? givenAssets, IReadOnlyCollection<Asset>? receivedAssets, bool accepted) {
		ActiveTrackedOffers.TryRemove(offerID, out (string BotName, TrackedOffer Offer) active);
		TrackedOffer? tracked = active.Offer;

		List<ulong> givenIDs = givenAssets?.Select(asset => asset.AssetID).ToList() ?? tracked?.GivenAssetIDs ?? new List<ulong>();
		List<ulong> receivedIDs = receivedAssets?.Select(asset => asset.AssetID).ToList() ?? tracked?.ReceivedAssetIDs ?? new List<ulong>();

		UnreserveAssetIDs(sourceSteamID, givenIDs);
		UnreserveAssetIDs(partnerSteamID, receivedIDs);

		string ownerBotName = !string.IsNullOrEmpty(botName) ? botName : active.BotName;
		if (!string.IsNullOrEmpty(ownerBotName)) {
			ReleaseCapacity(ownerBotName, partnerSteamID, offerID);
		}

		if (accepted) {
			ApplyAcceptedTransfer(sourceSteamID, partnerSteamID, givenAssets, receivedAssets);
		} else {
			InvalidateCachedInventory(sourceSteamID);
			InvalidateCachedInventory(partnerSteamID);
		}
	}

	private void ApplyAcceptedTransfer(ulong sourceSteamID, ulong targetSteamID, IReadOnlyCollection<Asset>? given, IReadOnlyCollection<Asset>? received) {
		if (given != null) {
			HashSet<ulong> givenIDs = given.Select(asset => asset.AssetID).ToHashSet();
			UpdateCachedInventory(sourceSteamID, cards => {
				cards.RemoveAll(asset => givenIDs.Contains(asset.AssetID));
				AddAssets(cards, received);
			});
		}

		if (targetSteamID != 0 && received != null) {
			HashSet<ulong> receivedIDs = received.Select(asset => asset.AssetID).ToHashSet();
			UpdateCachedInventory(targetSteamID, cards => {
				cards.RemoveAll(asset => receivedIDs.Contains(asset.AssetID));
				AddAssets(cards, given);
			});
		}
	}

	private static void UpdateCachedInventory(ulong steamID, Action<List<Asset>> update) {
		lock (InventoriesLock) {
			if (!Inventories.TryGetValue(steamID, out CachedInventory? cached)) {
				return;
			}

			var cards = new List<Asset>(cached.Cards);
			update(cards);
			Inventories[steamID] = new CachedInventory(cached.At, cards);
		}
	}

	private static void InvalidateCachedInventory(ulong steamID) {
		lock (InventoriesLock) {
			Inventories.TryRemove(steamID, out _);
		}
	}

	private void AddAssets(List<Asset> cards, IReadOnlyCollection<Asset>? assets) {
		if (assets == null) {
			return;
		}

		HashSet<ulong> known = cards.Select(asset => asset.AssetID).ToHashSet();
		foreach (Asset asset in assets) {
			if (IsMatchableAsset(asset) && known.Add(asset.AssetID)) {
				cards.Add(asset);
			}
		}
	}

	private static void MergeBlacklistEntry(ulong steamID, BlacklistEntry incoming) {
		lock (BlacklistLock) {
			if (!AutoBlacklist.TryGetValue(steamID, out BlacklistEntry? existing)) {
				AutoBlacklist[steamID] = incoming;

				return;
			}

			if (incoming.Count > existing.Count) {
				existing.Count = incoming.Count;
			}

			if (existing.LastStrikeScan.Length == 0 && incoming.LastStrikeScan.Length > 0) {
				existing.LastStrikeScan = incoming.LastStrikeScan;
			}

			if (incoming.BlacklistedAt != default && (existing.BlacklistedAt == default || incoming.BlacklistedAt < existing.BlacklistedAt)) {
				existing.BlacklistedAt = incoming.BlacklistedAt;
			}
		}
	}

	private static BlacklistEntry CloneBlacklistEntry(BlacklistEntry entry) => new() {
		Count = entry.Count,
		LastStrikeScan = entry.LastStrikeScan,
		BlacklistedAt = entry.BlacklistedAt,
	};

	private static List<TrackedOffer> GetTrackedOffers(string botName) {
		lock (TrackedOffersLock) {
			return TrackedOffers.TryGetValue(botName, out List<TrackedOffer>? offers) ? new List<TrackedOffer>(offers) : new List<TrackedOffer>();
		}
	}

	private static List<string> GetTrackedBotNames() {
		lock (TrackedOffersLock) {
			return TrackedOffers.Keys.ToList();
		}
	}

	private static void UpdateTrackedOffers(string botName, Func<List<TrackedOffer>, List<TrackedOffer>> update) {
		lock (TrackedOffersLock) {
			List<TrackedOffer> offers = TrackedOffers.GetOrAdd(botName, _ => new List<TrackedOffer>());
			TrackedOffers[botName] = update(offers);
		}
	}

	private void TrackSentOffer(Bot source, MatchTarget target, List<Asset> give, List<Asset> receive, HashSet<ulong>? offerIDs, HashSet<ulong>? mobileOfferIDs) {
		if (offerIDs == null || offerIDs.Count == 0) {
			return;
		}

		var added = new List<TrackedOffer>();

		foreach (ulong offerID in offerIDs) {
			added.Add(new TrackedOffer {
				OfferID = offerID,
				PartnerSteamID = target.SteamID,
				PartnerName = target.Name,
				IsListing = target.Name.StartsWith("listing:", StringComparison.Ordinal),
				IsMobile = mobileOfferIDs?.Contains(offerID) ?? false,
				ScanID = CurrentScanId,
				SentAt = DateTime.UtcNow,
				GivenAssetIDs = give.Select(asset => asset.AssetID).ToList(),
				ReceivedAssetIDs = receive.Select(asset => asset.AssetID).ToList(),
			});
		}

		UpdateTrackedOffers(source.BotName, offers => {
			offers.AddRange(added);

			return offers;
		});

		List<ulong> givenIDs = give.Select(asset => asset.AssetID).ToList();
		List<ulong> receivedIDs = receive.Select(asset => asset.AssetID).ToList();

		ReserveAssetIDs(source.SteamID, givenIDs);
		ReserveAssetIDs(target.SteamID, receivedIDs);
		foreach (TrackedOffer offer in added) {
			ActiveTrackedOffers.TryAdd(offer.OfferID, (source.BotName, offer));
		}

		UpdateCachedInventory(source.SteamID, cards => {
			cards.RemoveAll(asset => givenIDs.Contains(asset.AssetID));
			AddAssets(cards, receive);
		});
		UpdateCachedInventory(target.SteamID, cards => {
			cards.RemoveAll(asset => receivedIDs.Contains(asset.AssetID));
			AddAssets(cards, give);
		});
		SaveBotState(source);
	}

	private static ulong ReadUInt64(JsonElement parent, string name) => parent.TryGetProperty(name, out JsonElement value) && value.TryGetUInt64(out ulong result) ? result : 0;

	private static string? ReadString(JsonElement parent, string name) => parent.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	private static List<ulong> ReadIDList(JsonElement parent, string name) {
		var result = new List<ulong>();
		if (parent.TryGetProperty(name, out JsonElement array) && array.ValueKind == JsonValueKind.Array) {
			foreach (JsonElement item in array.EnumerateArray()) {
				if (item.TryGetUInt64(out ulong value)) {
					result.Add(value);
				}
			}
		}

		return result;
	}

	private static string JsonString(string? value) {
		if (value == null) {
			return "null";
		}

		var result = new StringBuilder("\"");
		for (int index = 0; index < value.Length; index++) {
			char character = value[index];
			switch (character) {
				case '"':
					result.Append("\\\"");
					break;
				case '\\':
					result.Append("\\\\");
					break;
				case '\b':
					result.Append("\\b");
					break;
				case '\f':
					result.Append("\\f");
					break;
				case '\n':
					result.Append("\\n");
					break;
				case '\r':
					result.Append("\\r");
					break;
				case '\t':
					result.Append("\\t");
					break;
				default:
					if (char.IsHighSurrogate(character) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1])) {
						result.Append(character).Append(value[++index]);
					} else if (char.IsSurrogate(character) || character < 0x20) {
						result.Append("\\u").Append(((int) character).ToString("x4", CultureInfo.InvariantCulture));
					} else {
						result.Append(character);
					}

					break;
			}
		}

		result.Append('"');

		return result.ToString();
	}

	private static string JsonIDs(IEnumerable<ulong> ids) => "[" + string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]";

	private static string SerializeBlacklist() {
		Dictionary<ulong, BlacklistEntry> snapshot;
		lock (BlacklistLock) {
			snapshot = AutoBlacklist.ToDictionary(entry => entry.Key, entry => CloneBlacklistEntry(entry.Value));
		}

		var entries = new List<string>();

		foreach ((ulong steamID, BlacklistEntry entry) in snapshot) {
			entries.Add("{\"SteamID\":" + steamID.ToString(CultureInfo.InvariantCulture)
				+ ",\"Count\":" + entry.Count.ToString(CultureInfo.InvariantCulture)
				+ ",\"LastStrikeScan\":" + JsonString(entry.LastStrikeScan)
				+ ",\"BlacklistedAt\":" + JsonString(entry.BlacklistedAt == default ? "" : entry.BlacklistedAt.ToString("O", CultureInfo.InvariantCulture)) + "}");
		}

		return "[" + string.Join(",", entries) + "]";
	}

	private void SaveBotState(Bot? bot) {
		if (bot == null) {
			return;
		}

		lock (StateSaveLock) {
			try {
				var offers = new StringBuilder("[");
				bool first = true;

				foreach (TrackedOffer offer in GetTrackedOffers(bot.BotName)) {
					if (!first) {
						offers.Append(',');
					}

					first = false;
					offers.Append("{\"OfferID\":").Append(offer.OfferID.ToString(CultureInfo.InvariantCulture))
						.Append(",\"PartnerSteamID\":").Append(offer.PartnerSteamID.ToString(CultureInfo.InvariantCulture))
						.Append(",\"PartnerName\":").Append(JsonString(offer.PartnerName))
						.Append(",\"IsListing\":").Append(offer.IsListing ? "true" : "false")
						.Append(",\"IsMobile\":").Append(offer.IsMobile ? "true" : "false")
						.Append(",\"ScanID\":").Append(JsonString(offer.ScanID))
						.Append(",\"SentAt\":").Append(JsonString(offer.SentAt.ToString("O", CultureInfo.InvariantCulture)))
						.Append(",\"GivenAssetIDs\":").Append(JsonIDs(offer.GivenAssetIDs))
						.Append(",\"ReceivedAssetIDs\":").Append(JsonIDs(offer.ReceivedAssetIDs))
						.Append('}');
				}

				offers.Append(']');

				using JsonDocument offersDocument = JsonDocument.Parse(offers.ToString());
				using JsonDocument blacklistDocument = JsonDocument.Parse(SerializeBlacklist());
				bot.BotDatabase.SaveToJsonStorage(OffersStorageKey, offersDocument.RootElement.Clone());
				bot.BotDatabase.SaveToJsonStorage(BlacklistStorageKey, blacklistDocument.RootElement.Clone());
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not save tracking state for {bot.BotName}: {e.Message}");
			}
		}
	}

	private void SaveBlacklist() {
		lock (StateSaveLock) {
			try {
				using JsonDocument document = JsonDocument.Parse(SerializeBlacklist());
				JsonElement blacklist = document.RootElement.Clone();

				foreach (Bot bot in Bot.BotsReadOnly?.Values ?? Enumerable.Empty<Bot>()) {
					try {
						bot.BotDatabase.SaveToJsonStorage(BlacklistStorageKey, blacklist);
					} catch (Exception e) {
						ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not save the blacklist for {bot.BotName}: {e.Message}");
					}
				}
			} catch (Exception e) {
				ASF.ArchiLogger.LogGenericWarning($"[{Name}] Could not serialize the blacklist: {e.Message}");
			}
		}
	}

	private sealed record CachedInventory(DateTime At, List<Asset> Cards);

	private sealed class BlacklistEntry {
		public int Count { get; set; }
		public string LastStrikeScan { get; set; } = "";
		public DateTime BlacklistedAt { get; set; }
	}

	private sealed class TrackedOffer {
		[JsonPropertyName("OfferID")]
		public ulong OfferID { get; set; }

		[JsonPropertyName("PartnerSteamID")]
		public ulong PartnerSteamID { get; set; }

		[JsonPropertyName("PartnerName")]
		public string PartnerName { get; set; } = "";

		[JsonPropertyName("IsListing")]
		public bool IsListing { get; set; }

		[JsonPropertyName("IsMobile")]
		public bool IsMobile { get; set; }

		[JsonPropertyName("ScanID")]
		public string ScanID { get; set; } = "";

		[JsonPropertyName("SentAt")]
		public DateTime SentAt { get; set; }

		[JsonPropertyName("GivenAssetIDs")]
		public List<ulong> GivenAssetIDs { get; set; } = new();

		[JsonPropertyName("ReceivedAssetIDs")]
		public List<ulong> ReceivedAssetIDs { get; set; } = new();
	}
}
