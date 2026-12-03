namespace StackManager.Patches
{
	/// <summary>
	/// Keeps the pieces of a carcass award out of the stacks that are already in the bag.
	/// </summary>
	/// <remarks>
	/// The award asks for one unit at a time, and each ask may be answered by merging into an existing stack instead
	/// of creating an item. When it is, the award call returns that stack, and the share the award writes for its
	/// last part lands on the stack's calories rather than on the part's. Refusing the merge for the length of the
	/// award leaves every piece as its own item with its own calories, which is the state the game is written for;
	/// the units are then joined by the ordinary sweep, which moves counts and never rewrites calories.
	/// This is the setting that trades a moment of extra grid slots for not having to repair anything.
	/// </remarks>
	[HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.InstantiateItemInPlayerInventory),
		[typeof(GearItem), typeof(int), typeof(float), typeof(PlayerManager.InventoryInstantiateFlags)])]
	internal class PlayerManager_InstantiateItemInPlayerInventory_KeepApart
	{
		public static void Prefix(ref PlayerManager.InventoryInstantiateFlags __3)
		{
			try
			{
				if (!CarcassAward.InProgress) return;

				__3 |= PlayerManager.InventoryInstantiateFlags.DoNotStack;
			}
			catch (Exception e)
			{
				DebugLog.Write($"Award keep apart failed: {e.Message}");
			}
		}
	}
}
