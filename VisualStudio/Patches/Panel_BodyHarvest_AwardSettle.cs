namespace StackManager.Patches
{
	/// <summary>
	/// Marks the span of one carcass award, and repairs or bypasses the write that span performs.
	/// </summary>
	/// <remarks>
	/// The award hands meat out one whole unit at a time, and the last piece is a part whose share the award writes
	/// over the calories of whatever the award call returned. Two ways to keep that write harmless are offered; this
	/// class opens and closes the window both of them need.
	/// </remarks>
	[HarmonyPatch(typeof(Panel_BodyHarvest), "TransferGearFromCarcassToInventoryByWeight")]
	internal class Panel_BodyHarvest_AwardSettle
	{
		public static void Prefix()
		{
			if (!Settings.Instance.AwardPiecesApart) return;

			CarcassAward.Enter();
		}

		public static void Postfix()
		{
			try
			{
				if (Settings.Instance.AwardPiecesApart) CarcassAward.Leave();

				StackContentSync.SettleMergedNotes();
			}
			catch (Exception e)
			{
				DebugLog.Write($"Award settle failed: {e.Message}");
			}
		}
	}
}
