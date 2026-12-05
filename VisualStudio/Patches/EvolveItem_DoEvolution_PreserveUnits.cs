namespace StackManager.Patches
{
	/// <summary>Keeps the units the game throws away when it evolves one item into another.</summary>
	/// <remarks>
	/// Hooks <c>Il2Cpp.EvolveItem.DoEvolution</c> (Prefix). The game instantiates the target prefab exactly once and
	/// then destroys the whole source stack, so a stack of N units becomes a single item and N-1 units vanish - herb
	/// leaves dropped on the ground and dried after three game days is that path. The copy for the units the game is
	/// about to discard is built here, while the source still exists, so it inherits the source's condition and place.
	/// See docs/DEBUG-evolution-units.md.
	/// </remarks>
	[HarmonyPatch(typeof(EvolveItem), nameof(EvolveItem.DoEvolution))]
	internal class EvolveItem_DoEvolution_PreserveUnits
	{
		/// <summary>Builds the copy for the units the game is about to destroy together with the source</summary>
		public static void Prefix(EvolveItem __instance)
		{
			try
			{
				Preserve(__instance);
			}
			catch (Exception ex)
			{
				// DoEvolution is reached from a per frame threshold check, so a throw here would repeat every frame
				DebugLog.Write($"Evolve::preserve failed: {ex.GetType().Name} {ex.Message}");
			}
		}

		private static void Preserve(EvolveItem evolve)
		{
			if (evolve == null) return;
			if (Main.Config == null) return;
			if (GameManager.IsMainMenuActive()) return;

			GearItem source = evolve.m_GearItem;
			GearItem target = evolve.m_GearItemToBecome;
			if (source == null || target == null) return;

			StackableItem stack = source.m_StackableItem;
			if (stack == null) return;

			int units = stack.m_Units;
			if (units <= 1) return;

			PlayerManager player = GameManager.GetPlayerManagerComponent();
			if (player == null) return;

			// Evolved while inspected: the game keeps the source and only swaps what is on screen
			if (player.m_InspectModeActive && source == player.m_Gear) return;

			string targetName = CommonUtilities.NormalizeName(target.name) ?? string.Empty;
			int remaining = units - 1;

			GearItem copy = player.InstantiateItemAtLocation(target, 1, source.transform.position, false);
			if (copy == null)
			{
				Report(targetName, remaining, "the game did not spawn the copy");
				return;
			}

			// Only an item that is counted, not measured, may hold more than one unit. A food, powder or liquid copy
			// states one unit's worth, and the repair rules would read a count set on top of that as an error.
			if (copy.m_FoodItem != null || copy.m_LiquidItem != null || copy.m_PowderItem != null)
			{
				UnityEngine.Object.Destroy(copy.gameObject);

				Report(targetName, remaining, "the target is measured by content, left to the game");
				return;
			}

			if (!DisableDecay.TryEnsureStackable(copy))
			{
				UnityEngine.Object.Destroy(copy.gameObject);

				Report(targetName, remaining, "the copy could not be made stackable");
				return;
			}

			StackableItem copyStack = copy.m_StackableItem;
			if (copyStack == null)
			{
				UnityEngine.Object.Destroy(copy.gameObject);

				Report(targetName, remaining, "the copy lost its stackable component");
				return;
			}

			copyStack.m_Units = remaining;
			copyStack.m_DefaultUnitsInItem = 1;

			// Same condition the game hands the item it evolves itself, so the copies do not outlive or outrank it
			float maxHP = copy.m_GearItemData == null ? 0f : copy.m_GearItemData.MaxHP;
			if (maxHP > 0f)
			{
				copy.m_CurrentHP = Mathf.Clamp01(source.GetNormalizedCondition()) * maxHP;
			}

			if (source.m_InPlayerInventory)
			{
				Inventory inventory = GameManager.GetInventoryComponent();
				if (inventory == null)
				{
					UnityEngine.Object.Destroy(copy.gameObject);

					Report(targetName, remaining, "no inventory to put the copy in");
					return;
				}

				inventory.AddGear(copy);
			}
			else if (source.m_InsideContainer && source.m_LastContainer != null)
			{
				source.m_LastContainer.AddGear(copy);
			}

			DebugLog.Write($"Evolve::preserve {targetName} x{remaining} ({source.name} held {units})");
		}

		/// <summary>Player visible, because it describes units the player is about to lose</summary>
		private static void Report(string name, int units, string why)
		{
			Main.Logger.Log($"Evolve: kept 1 of the {units + 1} units of {name}, {why}", FlaggedLoggingLevel.Always);
		}
	}
}
