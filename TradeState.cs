using System;
using System.Collections.Generic;
using System.Globalization;
using ArchiSteamFarm.Steam.Data;

namespace ASFBulkMatch;

internal sealed class InventoryView {
	internal ulong SteamID { get; }
	internal Dictionary<ulong, Asset> Assets { get; } = new();
	internal Dictionary<string, GroupView> Groups { get; } = new(StringComparer.Ordinal);

	internal InventoryView(ulong steamID, IEnumerable<Asset>? assets = null, HashSet<ulong>? reservedAssetIDs = null) {
		SteamID = steamID;

		if (assets != null) {
			foreach (Asset asset in assets) {
				if (reservedAssetIDs == null || !reservedAssetIDs.Contains(asset.AssetID)) {
					Assets[asset.AssetID] = asset;
				}
			}
		}

		Rebuild();
	}

	internal void RemoveAssetIDs(IEnumerable<ulong> assetIDs) {
		foreach (ulong assetID in assetIDs) {
			Assets.Remove(assetID);
		}

		Rebuild();
	}

	internal void AddAssets(IEnumerable<Asset> assets) {
		foreach (Asset asset in assets) {
			Assets[asset.AssetID] = asset;
		}

		Rebuild();
	}

	internal void ApplyTransfer(IReadOnlyCollection<ulong> givenIDs, IReadOnlyCollection<Asset> receivedAssets) => ApplyTransfer(givenIDs, (IEnumerable<Asset>) receivedAssets);

	internal void ApplyTransfer(IEnumerable<ulong> removedIDs, IEnumerable<Asset> addedAssets) {
		foreach (ulong assetID in removedIDs) {
			Assets.Remove(assetID);
		}

		foreach (Asset asset in addedAssets) {
			Assets[asset.AssetID] = asset;
		}

		Rebuild();
	}

	internal void Rebuild() {
		Groups.Clear();

		foreach (Asset asset in Assets.Values) {
			string key = GroupKey(asset);
			if (!Groups.TryGetValue(key, out GroupView? group)) {
				group = new GroupView(asset.RealAppID, asset.Type, asset.Rarity);
				Groups[key] = group;
			}

			group.Add(asset);
		}

		foreach (GroupView group in Groups.Values) {
			group.Rebuild();
		}
	}

	internal static string AssetKey(Asset asset) => asset.AppID.ToString(CultureInfo.InvariantCulture) + "|" + asset.ContextID.ToString(CultureInfo.InvariantCulture) + "|" + asset.AssetID.ToString(CultureInfo.InvariantCulture);

	internal static string ClassKey(Asset asset) => asset.ClassID.ToString(CultureInfo.InvariantCulture) + "|" + asset.InstanceID.ToString(CultureInfo.InvariantCulture);

	internal static string GroupKey(Asset asset) => asset.RealAppID.ToString(CultureInfo.InvariantCulture) + "|" + ((int) asset.Type).ToString(CultureInfo.InvariantCulture) + "|" + ((int) asset.Rarity).ToString(CultureInfo.InvariantCulture);
}

internal sealed class GroupView {
	internal uint RealAppID { get; }
	internal EAssetType Type { get; }
	internal EAssetRarity Rarity { get; }
	internal Dictionary<string, List<Asset>> ClassAssets { get; } = new(StringComparer.Ordinal);
	internal Dictionary<string, int> ClassCounts { get; } = new(StringComparer.Ordinal);
	internal HashSet<string> SurplusClasses { get; } = new(StringComparer.Ordinal);
	internal HashSet<string> NeededClasses { get; } = new(StringComparer.Ordinal);
	internal List<Asset> Surplus { get; } = new();
	internal List<Asset> Needed { get; } = new();

	internal GroupView(uint realAppID, EAssetType type, EAssetRarity rarity) {
		RealAppID = realAppID;
		Type = type;
		Rarity = rarity;
	}

	internal void Add(Asset asset) {
		string classKey = InventoryView.ClassKey(asset);
		if (!ClassAssets.TryGetValue(classKey, out List<Asset>? assets)) {
			assets = new List<Asset>();
			ClassAssets[classKey] = assets;
		}

		assets.Add(asset);
	}

	internal void Rebuild() {
		ClassCounts.Clear();
		SurplusClasses.Clear();
		NeededClasses.Clear();
		Surplus.Clear();
		Needed.Clear();

		foreach ((string classKey, List<Asset> assets) in ClassAssets) {
			int count = 0;
			foreach (Asset asset in assets) {
				count += (int) asset.Amount;
			}

			ClassCounts[classKey] = count;
		}

		int minimum = int.MaxValue;
		foreach (int count in ClassCounts.Values) {
			if (count < minimum) {
				minimum = count;
			}
		}

		foreach ((string classKey, List<Asset> assets) in ClassAssets) {
			bool isSurplus = ClassCounts[classKey] > minimum;
			if (isSurplus) {
				SurplusClasses.Add(classKey);
			} else {
				NeededClasses.Add(classKey);
			}

			foreach (Asset asset in assets) {
				if (isSurplus) {
					Surplus.Add(asset);
				} else {
					Needed.Add(asset);
				}
			}
		}
	}
}

internal sealed class BotCapacity {
	internal int Slots;
	internal Dictionary<ulong, int> PartnerCounts { get; } = new();
	internal HashSet<ulong> ActiveOfferIDs { get; } = new();
}
