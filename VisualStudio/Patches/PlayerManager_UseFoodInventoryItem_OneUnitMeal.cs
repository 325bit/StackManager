namespace StackManager.Patches
{
	/// <summary>
	/// Hands a meal one unit of its own instead of the stack it was started from.
	/// </summary>
	/// <remarks>
	/// The vanilla action reads its argument once, writes it into <c>m_FoodItemEaten</c> and pays the meal against that
	/// item's calorie field. On a stack that field is stated per unit and shared by all of them, so a presentation that
	/// pays the meal out over a timeline lowers the reading of the whole pile; the unit count is then settled by native
	/// code and the leftover piece is spliced out at the end, neither of which any hook can see. Swapping the argument
	/// before the vanilla body runs puts the action, the calories it pays and the piece it destroys on the same unit,
	/// which is the state the game is written for. High priority so it happens before the presentation mods configure
	/// the item they were handed.
	/// See docs/DEBUG-meal-and-repair-race.md.
	/// </remarks>
	[HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.UseFoodInventoryItem))]
	[HarmonyPriority(Priority.High)]
	internal class PlayerManager_UseFoodInventoryItem_OneUnitMeal
	{
		public static void Prefix(ref GearItem? __0)
		{
			try
			{
				StackContentSync.TryHandOneUnitToMeal(ref __0, "eat started");
			}
			catch (Exception e)
			{
				DebugLog.Write($"Meal split failed: {e.Message}");
			}
		}
	}
}
