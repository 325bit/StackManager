using Il2CppTLD.Gear;
using Il2CppTLD.IntBackedUnit;

namespace StackManager.Utilities
{
	/// <summary>
	/// Keeps what a stack physically holds in step with the number of units it claims to hold.
	/// </summary>
	/// <remarks>
	/// Two different kinds of amount live inside a single gear item.
	/// A powder keeps its weight in <see cref="PowderItem.m_Weight"/> and a liquid its volume in
	/// <see cref="LiquidItem.m_Liquid"/>; both describe the stack as a whole.
	/// Food and plain gear keep one unit's worth in <see cref="FoodItem.m_CaloriesRemaining"/> and
	/// <see cref="GearItem.WeightKG"/>, and the game multiplies that by the unit count on its own.
	/// Two things go wrong with that, and both are repaired here:
	/// a unit count that moves while the amount stays put - dropping one bag out of a stack of three left the stack
	/// still claiming the weight of all three - and an amount that moves while the count stays put - a recipe taking
	/// 0.5 kg out of a stack of five 1 kg pieces left it holding four and a half units while still calling itself five.
	/// The first is repaired by scaling the amount with the count, the second by splitting the stack into whole units
	/// plus a separate partial unit, so a stack never holds anything that is not a full unit.
	/// </remarks>
	public static class StackContentSync
	{
		/// <summary>Amounts are floats, so this is the residue that still counts as nothing left over</summary>
		private const float Epsilon = 0.002f;

		/// <summary>
		/// A deficit smaller than this many units is treated as a whole unit.
		/// </summary>
		/// <remarks>
		/// Floating point adds and subtracts leave residues of a few grams on a kilo. Splitting those off would
		/// produce a never ending stream of 0.999 unit leftovers that immediately want to merge back.
		/// </remarks>
		private const float SnapFraction = 0.02f;

		/// <summary>How long the amount in a stack has to sit still before the idle check splits it</summary>
		private const float SettleSeconds = 0.8f;

		/// <summary>Ticks are held back this long after a save was applied, while the inventory is still filling up</summary>
		private const float LoadHoldSeconds = 6f;

		/// <summary>
		/// How far past what its unit count can hold a stack may sit before the excess is cut back, in units.
		/// </summary>
		/// <remarks>
		/// Used only for the upper bound. Rounding never makes an amount grow, so anything above a single unit's
		/// worth has come from one item being handed the amount of the stack it was split off from.
		/// Measured against the amount of one unit and not against the total: a stack of a hundred bags can lose a
		/// whole bag and still sit within one percent of its total, which is how a container stack kept the content of
		/// the unit that had just been taken out of it.
		/// </remarks>
		private const float ClampTolerance = 0.01f;

		public enum ContentKind
		{
			None,
			Powder,
			Liquid,
			Food
		}

		/// <summary>What one item is about to hand to the stack it merges into</summary>
		/// <remarks>
		/// Carried between the two halves of a merge hook: the amount has to be read while the item still exists and
		/// poured in after the game has raised the unit count of the stack that took it.
		/// </remarks>
		public struct MergePart
		{
			public bool Valid;
			public ContentKind Kind;
			public float Content;
		}

		/// <summary>What one full unit of a prefab holds, recorded from the prefab itself</summary>
		private sealed class Baseline
		{
			public ContentKind Kind;
			public float UnitContent;    // kg for a powder, litres for a liquid, calories for food
			public float UnitWeightKg;   // what a single full unit weighs, container included
			public float UnitLimit;      // powder weight limit or liquid capacity of one unit
		}

		/// <summary>The amount a stack was last seen in step with</summary>
		private sealed class Track
		{
			public GearItem Gear = null!;
			public int Units;
			public float Content;
			public float PendingContent;
			public float PendingSince;
		}

		private static readonly Dictionary<string, Baseline> s_Baselines = new();
		/// <summary>Reused by the food branch of <see cref="TryGetBaseline"/>, whose result is read and dropped at once</summary>
		private static readonly Baseline s_FoodBaseline = new();
		private static readonly Dictionary<int, Track> s_Tracks = new();

		/// <summary>Ceiling on tracked stacks; the table is emptied when it is passed, see <see cref="PruneTracks"/></summary>
		private const int TrackLimit = 4096;

		/// <summary>
		/// Ceiling on the pieces <see cref="Unstack"/> builds in one pass, so a damaged save cannot turn the sweep into a
		/// burst of hundreds of instantiates.
		/// </summary>
		private const int UnstackLimit = 30;

		private static readonly HashSet<string> s_Reported = new();

		/// <summary>A stack that just took a merge in, and the unit count it had afterwards</summary>
		private sealed class MergeNote
		{
			public GearItem? Gear;
			public float Time;
			public int Units;
		}

		/// <summary>
		/// Stacks the game merged into, keyed by instance id, until the amount on them is read again.
		/// </summary>
		/// <remarks>
		/// A merge raises the unit count and leaves the amount alone, so a stack that took a whole unit in is
		/// indistinguishable from one that did not. The carcass award then writes the leftover's share into the calories
		/// of whatever the merge returned - the stack itself - which no other writer does. Recording the count at the
		/// moment of the merge is what tells the two states apart afterwards.
		/// </remarks>
		private static readonly Dictionary<int, MergeNote> s_MergeNotes = new();

		/// <summary>
		/// How long a merge stays recorded. The award writes the part's share about a millisecond after the merge, so
		/// one sweep is enough; the margin only covers the sweep landing late. Kept short on purpose: a note that
		/// outlived it would let a later bite out of the stack look like that same write.
		/// </summary>
		private const float MergeNoteSeconds = 1f;

		/// <summary>Set only while the notes of one award are being settled, so no other look can spend them</summary>
		private static bool s_SettlingMerges;

		/// <summary>
		/// Gear items that left the inventory and have to be looked at on the next tick.
		/// </summary>
		/// <remarks>
		/// A dropped item sits in the world, not in the inventory, so the sweep never reaches it. It is also the item
		/// that most needs the check: the game builds it by cloning the whole stack and then lowering its unit count,
		/// which leaves one unit carrying the amount of all of them - a single bag of flour that reports 4.5 kg.
		/// </remarks>
		private static readonly List<GearItem> s_Watch = new();

		private static bool s_Loading;
		private static bool s_Busy;
		private static float s_LastLoadActivity = -1000f;

		/// <summary>True while a save is being applied, where contents must be taken at face value</summary>
		public static bool IsLoading => s_Loading;

		public static void BeginLoad()
		{
			s_Loading = true;
		}

		public static void EndLoad()
		{
			s_Loading = false;
			s_LastLoadActivity = Time.unscaledTime;
		}

		/// <summary>
		/// Records what a single unit of this prefab holds, so a stack can be rebuilt from an amount later on.
		/// </summary>
		/// <remarks>
		/// Called the moment the component is added, which happens in <see cref="GearItem.Awake"/> on a freshly
		/// spawned prefab: at that point the item still carries exactly one unit worth of everything.
		/// Food is the exception - see <see cref="UnitContentOf"/> - and is never read back from here.
		/// </remarks>
		public static void RecordBaseline(GearItem? gi)
		{
			if (gi == null) return;

			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;
			if (string.IsNullOrWhiteSpace(name)) return;
			if (s_Baselines.ContainsKey(name)) return;

			ContentKind kind = ReadContent(gi, out float content);
			if (kind == ContentKind.None) return;

			s_Baselines[name] = new Baseline
			{
				Kind = kind,
				UnitContent = UnitContentOf(gi, kind, content),
				UnitWeightKg = UnitWeightOf(gi, kind),
				UnitLimit = ReadLimit(gi, kind)
			};
		}

		/// <summary>
		/// How much one whole unit of this item holds.
		/// </summary>
		/// <remarks>
		/// A food item states its own ceiling in <see cref="FoodItem.m_CaloriesTotal"/>, and that number is not final
		/// when the item appears: a cooked pie is built from the raw one and only picks up its cooked calorie value a
		/// moment later. Reading the calories at that point records the raw value as if it were the size of a whole
		/// pie, and every later repair then trims a full pie back down to it - which is why freshly made pies never
		/// stacked. The ceiling the item reports is the only value that follows it through that change.
		/// </remarks>
		private static float UnitContentOf(GearItem gi, ContentKind kind, float content)
		{
			if (kind != ContentKind.Food) return content;

			FoodItem? food = gi.m_FoodItem;

			return food == null || food.m_CaloriesTotal <= 0f ? content : food.m_CaloriesTotal;
		}

		/// <summary>True when this mod is the one that made the prefab with that name stackable</summary>
		public static bool KnowsPrefab(string name)
		{
			return !string.IsNullOrWhiteSpace(name) && s_Baselines.ContainsKey(name);
		}

		/// <summary>
		/// Takes over a component that came along with a copied gear item, or one this mod just added.
		/// </summary>
		/// <remarks>
		/// The game splits a stack by cloning the whole gear item, which clones the <see cref="StackableItem"/> with it.
		/// That clone is a different component instance, so without this every rule in this mod would quietly skip it:
		/// a dropped bag would still merge with full ones and would never have its amount repaired.
		/// A copy is also clamped to whole units, because a copy that inherited the total of the stack it came from
		/// would hold several units worth of flour while calling itself a single bag.
		/// Idempotent on purpose: the food rule registers the component it just created a few lines earlier in the
		/// same Awake postfix, and a stack has to leave this method with a track no matter which of the two paths
		/// registered it. A bag without a track cannot be scaled by the first merge that lands on it, and the recount
		/// that follows the merge then reads the extra unit as a mistake and erases it.
		/// </remarks>
		public static void Adopt(GearItem? gi, string reason)
		{
			if (gi == null) return;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return;

			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;
			if (!KnowsPrefab(name)) return;

			if (!AddedStackables.Contains(stack)) AddedStackables.Register(stack);

			// A copy is clamped to what its own unit count can hold, because a copy that inherited the amount of the
			// stack it came from would hold several units worth of flour while calling itself a single bag.
			// This cannot be done here alone: the game raises the original, clones it, and only then lowers the count
			// on the clone, so at this point the clone usually still claims every unit of the stack. The watch list
			// below finishes the job once the count has settled.
			Clamp(gi, reason);

			// The other direction: a copy built from the prefab is handed a unit count but only the content of one
			FillToUnits(gi, reason);

			ReadContent(gi, out float content);

			s_Tracks[stack.GetInstanceID()] = new Track { Gear = gi, Units = Mathf.Max(1, stack.m_Units), Content = content };
		}

		/// <summary>Queues a gear item that just left the inventory for a check on the next tick</summary>
		public static void Watch(GearItem? gi)
		{
			if (gi == null) return;
			if (gi.m_StackableItem == null) return;

			s_Watch.Add(gi);
		}

		/// <summary>
		/// Cuts an amount back to what the unit count of the item can hold.
		/// </summary>
		/// <remarks>
		/// Every split the game does - dropping one unit out of a stack, moving units into another container, handing
		/// back the leftovers of a recipe - produces an item that started life as a copy of the whole stack. The copy
		/// keeps the shared amount, so a single unit ends up holding the amount of all of them. Nothing else in this
		/// class repairs that, because a stack of one is a legitimate state (it is what a partly used unit looks like),
		/// so the only way to tell a copy apart from a part is that a copy claims more than one unit can hold.
		/// Food is the exception, and it is cut back only while it claims several units: it states the amount of one
		/// unit, so a copy carries that amount and never the total of the stack it came from, and a single piece that
		/// is heavier than a unit is a real portion - that one belongs to the split in <see cref="Normalize"/>.
		/// </remarks>
		public static void Clamp(GearItem? gi, string reason)
		{
			if (gi == null) return;
			if (s_Loading) return;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return;
			if (!FoodStackingRules.IsOwnStack(gi)) return;

			ContentKind kind = ReadContent(gi, out float content);
			if (kind == ContentKind.None) return;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline))
			{
				// Nothing was ever recorded for this prefab, which happens on a save that already carries the
				// component. The stack is the only description of a unit left, and it is only trusted while the
				// amount still fits inside the container's own limit - a copy holding several units at once would
				// otherwise be taken as the shape of a single unit and become impossible to correct.
				float limit = ReadLimit(gi, kind);
				if (limit <= 0f) return;
				if (content > limit * Mathf.Max(1, stack.m_Units) * (1f + ClampTolerance)) return;

				baseline = EnsureBaseline(gi, stack, kind, content);
			}

			if (baseline == null || baseline.UnitContent <= 0f) return;

			int units = Mathf.Max(1, stack.m_Units);

			// Both kinds of item state their weight in a way the game scales again on its own, so a weight of our
			// own has to be put back. A powder or a liquid carries its amount in the weight field, so anything
			// stamped on top of it is added; a food carries one whole unit and is scaled by the calories, so the
			// share of a part must not be written into it.
			if (kind == ContentKind.Food) RepairFoodWeight(gi, baseline);
			else RestoreContainerWeight(gi, baseline);

			// Food states the amount of one unit, powder and liquid state the amount of the whole stack
			float expected = kind == ContentKind.Food ? baseline.UnitContent : baseline.UnitContent * units;
			if (expected <= 0f) return;

			// Allowance is one unit's worth times this fraction, not a fraction of the whole total, see ClampTolerance
			if (content <= expected + baseline.UnitContent * ClampTolerance) return;

			// A single food unit holding more than one unit's worth is not a copy of a stack: food keeps the amount of
			// one unit, so a copy inherits that amount and never the total of the stack it came from. What this shape
			// is instead is a portion heavier than a unit, which is exactly what a carcass hands out - and cutting it
			// back here deletes the difference. The split in Normalize turns it into whole units plus a part.
			if (kind == ContentKind.Food && units < 2) return;

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;

			SetWholeUnits(gi, kind, baseline, units);

			DebugLog.Write($"Stack content: {name} held {content:F3} for {units} units, cut back to {expected:F3} "
				+ $"({reason}) [{Audit(gi, kind)}]");
		}

		/// <summary>
		/// Grows a stack that was built from the prefab with more than one unit, which leaves it holding one unit's worth.
		/// </summary>
		/// <remarks>
		/// The game hands an item to a container or the bag by instantiating the prefab and then writing the unit count
		/// onto the copy, so a copy of three bottles carries the volume of one - the amount is never taken from the
		/// stack it was split off. A stack of ours always holds the amount of every unit in it, so an amount of exactly
		/// one unit on a higher count can only be that copy.
		/// Only call this at the moment such a copy is handed over. A stack a recipe has just taken something out of
		/// can look the same - three bags with two of them consumed also hold exactly one bag - and raising that one
		/// would hand the consumed amount back, which is why the sweep never does this.
		/// </remarks>
		public static void FillToUnits(GearItem? gi, string reason)
		{
			if (gi == null) return;
			if (s_Loading) return;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return;
			if (!AddedStackables.Contains(stack)) return;

			int units = stack.m_Units;
			if (units <= 1) return;

			ContentKind kind = ReadContent(gi, out float content);

			// Food and plain gear describe a single unit already, and the game multiplies that by the count itself
			if (kind != ContentKind.Powder && kind != ContentKind.Liquid) return;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline)) return;
			if (baseline == null || baseline.UnitContent <= 0f) return;

			// Only the signature of a copy made from the prefab, so a stack something took a part out of is left alone
			if (!Nearly(content, baseline.UnitContent)) return;

			SetWholeUnits(gi, kind, baseline, units);

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;
			float expected = baseline.UnitContent * units;

			DebugLog.Write($"Stack content: {name} was handed {units} units holding one unit's worth, "
				+ $"filled to {expected:F3} ({reason}) [{Audit(gi, kind)}]");
		}

		/// <summary>
		/// Changes how many units a stack claims, and the amount it holds with them.
		/// </summary>
		/// <remarks>
		/// Only for a caller that knows both numbers, which so far means a place that decides how much of a stack it
		/// is willing to take: a curing box that is part way full takes the units that fit and the rest stays behind
		/// as its own stack. The amount is scaled from the units the stack holds now, not from a full unit, so a stack
		/// of half eaten pieces keeps its ratio on both sides of the split.
		/// Merging and splitting stay where they are: those go through the game's own raising and lowering, and only
		/// the check below watches for a count that ran away from the amount.
		/// </remarks>
		public static bool Resize(GearItem? gi, int units, string reason)
		{
			if (gi == null) return false;
			if (s_Loading) return false;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return false;
			if (!AddedStackables.Contains(stack)) return false;

			int current = stack.m_Units;
			if (units < 1 || units == current) return false;

			ContentKind kind = ReadContent(gi, out float content);
			if (kind == ContentKind.None) return false;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline)) return false;
			if (baseline == null || baseline.UnitContent <= 0f) return false;

			// A weight written by a build before this one has to go before the count is trusted again
			if (kind == ContentKind.Food) RepairFoodWeight(gi, baseline);
			else RestoreContainerWeight(gi, baseline);

			ScaleTo(gi, kind, baseline, content, current, units);
			stack.m_Units = units;

			ReadContent(gi, out float after);
			s_Tracks[stack.GetInstanceID()] = new Track { Gear = gi, Units = units, Content = after };

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;

			DebugLog.Write($"Stack content: {name} resized from {current} to {units} units ({reason}) [{Audit(gi, kind)}]");

			return true;
		}

		/// <summary>
		/// Gives a bag the game has just built from an amount the unit count that amount stands for.
		/// </summary>
		/// <remarks>
		/// Powder never travels as an item: a salt tank, a recipe and a harvest all describe it as an amount, and the
		/// bag that carries it back into the pack is built from the prefab, so it starts at one unit and is then
		/// handed every kilo at once. Nothing else repairs that state - one bag holding six kilos of salt looks
		/// exactly like one bag that is two thirds used - so the count can only be read out of the amount here, at
		/// the moment the game hands it over.
		/// Whatever is left over after the whole units is split off by the same repair the idle check runs, so six
		/// and two thirds becomes six bags and one that is two thirds full.
		/// </remarks>
		public static bool RebuildFromAmount(GearItem? gi, ItemWeight amount, string reason)
		{
			if (gi == null) return false;
			if (s_Loading) return false;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return false;

			ContentKind kind = ReadContent(gi, out float content);
			if (kind == ContentKind.None) return false;

			// A food item states the amount of one unit, so an amount says how full it is, not how many there are
			if (kind == ContentKind.Food) return false;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline)) return false;
			if (baseline == null || baseline.UnitContent <= 0f) return false;

			// The amount that was handed over, not what the bag holds: it was built from the prefab a moment ago
			float held = ToKilograms(amount);
			if (held <= 0f) held = content;

			int whole = Mathf.FloorToInt(held / baseline.UnitContent + 0.001f);
			if (whole < 2 || whole <= stack.m_Units) return false;

			if (!AddedStackables.Contains(stack)) AddedStackables.Register(stack);

			// Written before the repair below: with a count of one, every amount looks like more than the bag can
			// hold, and the repair would cut it down to a single unit instead of reading the count out of it
			stack.m_Units = whole;

			Normalize(gi, stack, kind, content, reason);

			ReadContent(gi, out float after);
			s_Tracks[stack.GetInstanceID()] = new Track { Gear = gi, Units = stack.m_Units, Content = after };

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;

			DebugLog.Write($"Stack content: {name} came back as {stack.m_Units} units worth {held:F2} ({reason})");

			return true;
		}

		/// <summary>
		/// Reads the amount an item is about to hand to the stack it merges into.
		/// </summary>
		/// <remarks>
		/// The game's merge only raises the unit count of the stack that takes the item; it never moves a gram. That
		/// is right for food and plain gear, which describe one unit and are multiplied by the count, and it is right
		/// for a stack of full units, because a stack of three that takes a fourth holds four.
		/// It is wrong the moment the two sides hold different amounts. A bag with two thirds of its salt left that
		/// takes a stack of seven would keep claiming the salt of the single bag it was - and the repair that reads
		/// the count back would multiply that one bag by eight, which is how a bag lost half its salt every time it
		/// was put down next to a full stack. The amount therefore has to be carried across, so it is read here,
		/// while the item still exists and still agrees with itself.
		/// </remarks>
		public static MergePart CaptureMerge(GearItem? gi, int numUnits)
		{
			MergePart part = default;

			if (gi == null) return part;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return part;
			if (!AddedStackables.Contains(stack)) return part;

			ContentKind kind = ReadContent(gi, out float content);

			// Food and plain gear hold one unit's worth in a field the game multiplies by the count itself
			if (kind != ContentKind.Powder && kind != ContentKind.Liquid) return part;

			// A caller that hands over part of a stack is taken at its word, and only that share travels with it
			int held = Mathf.Max(1, stack.m_Units);
			float share = numUnits > 0 ? Mathf.Clamp01((float)numUnits / held) : 1f;

			part.Valid = true;
			part.Kind = kind;
			part.Content = content * share;

			return part;
		}

		/// <summary>
		/// Pours the amount a merge brought into the stack that took it.
		/// </summary>
		/// <remarks>
		/// Runs before the stack is brought back in step, because until the amount has arrived the count and the
		/// content describe two different stacks, and every repair that reads them agrees with whichever one it
		/// happens to read first - the amount would be cut to fit the count, or the count would be scaled to fit the
		/// amount, and the salt that was meant to come across would be gone either way.
		/// </remarks>
		public static void ApplyMerge(GearItem? target, MergePart part)
		{
			if (!part.Valid) return;
			if (target == null) return;

			StackableItem? stack = target.m_StackableItem;
			if (stack == null) return;
			if (!AddedStackables.Contains(stack)) return;

			ContentKind kind = ReadContent(target, out float content);

			// Merging only ever joins two items of the same prefab, so a mismatch means this is not that merge
			if (kind != part.Kind) return;

			float after = content + part.Content;
			int units = Mathf.Max(1, stack.m_Units);

			switch (kind)
			{
				case ContentKind.Powder:
					if (target.m_PowderItem == null) return;

					target.m_PowderItem.m_Weight = FromKilograms(after);
					ResizeLimit(target, kind, units, after);

					break;

				case ContentKind.Liquid:
					if (target.m_LiquidItem == null) return;

					target.m_LiquidItem.m_Liquid = ItemLiquidVolume.FromLiters(after);
					ResizeLimit(target, kind, units, after);

					break;

				default:
					return;
			}

			string name = CommonUtilities.NormalizeName(target.name) ?? target.name ?? string.Empty;

			DebugLog.Write($"Stack content: {name} took {part.Content:F3} in a merge, now holds {after:F3} "
				+ $"[{Audit(target, kind)}]");
		}

		/// <summary>
		/// Declares the amount a loaded stack carries to be the amount it should carry.
		/// </summary>
		/// <remarks>
		/// A save written by this build stores the total of every unit, so scaling it again on load would multiply a
		/// stack by its own unit count every time the game is started.
		/// A save written before that, or one left behind by a build that did not repair partial stacks, can still
		/// hold a count that does not match the amount. Those are marked as out of step - by storing a content value
		/// that never compares equal - so the next idle check splits them back into whole units.
		/// </remarks>
		public static void MarkLoaded(GearItem? gi)
		{
			StackableItem? stack = gi?.m_StackableItem;
			if (stack == null || gi == null) return;

			ContentKind kind = ReadContent(gi, out float content);

			s_Tracks[stack.GetInstanceID()] = new Track
			{
				Gear = gi,
				Units = stack.m_Units,
				Content = IsInStep(gi, stack, kind, content) ? content : float.NaN
			};
		}

		/// <summary>Forgets a component that is about to be destroyed</summary>
		public static void Forget(StackableItem? stack)
		{
			if (stack == null) return;

			s_Tracks.Remove(stack.GetInstanceID());
		}

		/// <summary>
		/// Takes the stackable component off a single unit that is not a complete unit.
		/// </summary>
		/// <remarks>
		/// The component is what lets a part be poured into a pile as one whole unit - a merge moves the count and
		/// nothing else, so a 0.63 kg piece hands over a kilo that was never there - and what lets a pile take a part
		/// in and spread the amount it is missing over every unit that joins. It is only meant for complete units, but
		/// the one place that decides this runs in <c>GearItem.Awake</c>, where every food item still holds the
		/// prefab's own value: a carcass remainder and every piece this class splits off therefore arrive carrying it.
		/// The load path has always removed it from a part, see <c>GearItem_Deserialize</c>; doing the same once the
		/// item has settled is what turns the rule into a property of the item instead of a check that every merge,
		/// every consolidation and every sort has to remember.
		/// </remarks>
		internal static void StripPartComponent(GearItem? gi, StackableItem? stack)
		{
			if (gi == null || stack == null) return;
			if (!AddedStackables.Contains(stack)) return;

			AddedStackables.TryUnregister(stack);
			Forget(stack);

			gi.m_StackableItem = null;
			UnityEngine.Object.Destroy(stack);

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;

			DebugLog.Write($"Unstackable {name}: it is a part, so it keeps the game's own behaviour");
		}

		/// <summary>
		/// Brings one stack back in step, acting on a change that has just been made.
		/// </summary>
		public static void EnsureSynced(GearItem? gi, string reason)
		{
			Reconcile(gi, reason, true);
		}

		/// <summary>
		/// Reads the unit count of a stack back out of the amount it holds, right after something merged into it.
		/// </summary>
		/// <remarks>
		/// A merge only ever adds to the count. When the stack that takes the units in was a part of a unit, the
		/// count now describes more than the amount does, and <see cref="EnsureSynced"/> cannot see it: that compares
		/// the amount against the last one it saw, and the amount did not move. This asks the ordinary repair instead,
		/// which keeps the units the amount covers and splits off whatever is left over.
		/// </remarks>
		public static void Settle(GearItem? gi, string reason)
		{
			if (s_Busy) return;

			s_Busy = true;

			try
			{
				SettleStack(gi, reason);
			}
			finally
			{
				s_Busy = false;
			}
		}

		/// <summary>Body of <see cref="Settle"/>, kept separate so the guard above covers every exit</summary>
		private static void SettleStack(GearItem? gi, string reason)
		{
			if (s_Loading) return;
			if (gi == null) return;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return;
			if (!FoodStackingRules.IsOwnStack(gi)) return;

			// A stack of one is allowed to be a part: that is exactly what the game itself hands out after a bite.
			// A single piece that is heavier than a unit is a different matter and still has to be split.
			if (stack.m_Units < 2 && !HoldsMoreThanOneUnit(gi)) return;
			if (!FoodStackingRules.IsPartialUnit(gi)) return;

			ContentKind kind = ReadContent(gi, out float content);
			if (kind == ContentKind.None) return;

			if (!Normalize(gi, stack, kind, content, reason)) return;

			ReadContent(gi, out content);

			s_Tracks[stack.GetInstanceID()] = new Track
			{
				Gear = gi,
				Units = stack.m_Units,
				Content = content
			};
		}

		/// <summary>
		/// Compares a stack against the amount it was last seen with and repairs whichever of the two moved.
		/// </summary>
		/// <param name="immediate">
		/// When set, an amount that moved is repaired straight away. Used by the hooks that know the action is over.
		/// When cleared the repair waits for the amount to stop moving, which is what the idle check uses - it must not
		/// split a stack out from under an eat or a craft that is still running.
		/// </param>
		public static void Reconcile(GearItem? gi, string reason, bool immediate)
		{
			if (s_Busy) return;

			s_Busy = true;

			try
			{
				ReconcileStack(gi, reason, immediate);
			}
			finally
			{
				s_Busy = false;
			}
		}

		/// <summary>
		/// Body of <see cref="Reconcile"/>, kept separate so the guard above covers every exit.
		/// </summary>
		/// <remarks>
		/// Writing the unit count back goes through the property setter, which is patched and would re-enter here in
		/// the middle of a repair. The guard above makes that re-entry a no-op instead of a second split.
		/// </remarks>
		private static void ReconcileStack(GearItem? gi, string reason, bool immediate)
		{
			if (s_Loading) return;
			if (gi == null) return;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return;
			if (!FoodStackingRules.IsOwnStack(gi)) return;

			int units = stack.m_Units;
			if (units <= 0) return;

			// Anything holding more than its unit count can account for is a copy of a stack, not a stack: repair that
			// first, so every comparison below is made against a sane amount
			Clamp(gi, reason);

			ContentKind kind = ReadContent(gi, out float content);
			int id = stack.GetInstanceID();

			// A part that has settled is not a stack, whatever component it arrived with. Stripping it here rather
			// than refusing it in every merge rule is what stops it being poured into a pile as a whole unit
			if (kind == ContentKind.Food && units <= 1 && !IsFresh(gi) && !FoodStackingRules.IsFullUnit(gi))
			{
				StripPartComponent(gi, stack);
				return;
			}

			// The carcass award merges the leftover into a stack and then writes the leftover's share over the
			// calories of whatever the merge returned - which is this stack. The merge itself is correct; the write
			// that follows is not, and it lands a millisecond later, so the note taken at merge time is the only
			// record of the count the stack should carry. Undo that write instead of letting the split below divide
			// by it and throw the difference away.
			// Only the settle pass can spend a note, and it runs once the award has finished writing. Everything
			// between the merge and that write - the transfer hooks, the merge hook's own sweep - therefore looks
			// at a stack that is still whole and would spend the note a millisecond too early.
			if (kind == ContentKind.Food && s_SettlingMerges && s_MergeNotes.ContainsKey(id))
			{
				s_MergeNotes.TryGetValue(id, out MergeNote? spent);
				s_MergeNotes.Remove(id);

				if (spent != null && spent.Units == units
					&& TryGetBaseline(gi, kind, out Baseline? mergeBaseline) && mergeBaseline != null
					&& mergeBaseline.UnitContent > 0f && content < mergeBaseline.UnitContent - Epsilon)
				{
					MergeNote note = spent;
					float share = Mathf.Clamp01(content / mergeBaseline.UnitContent);

					if (RepairSplitMerge(gi, stack, kind, mergeBaseline, note.Units, share, reason, out int keptUnits))
					{
						s_Tracks[id] = new Track
						{
							Gear = gi,
							Units = keptUnits,
							Content = mergeBaseline.UnitContent,
							PendingContent = mergeBaseline.UnitContent,
							PendingSince = 0f
						};

						return;
					}
				}
			}

			// A portion heavier than a unit is caught here, before anything repairs it, because the numbers on it at
			// this moment are the only record of which writer left it that way
			ReportOverfull(gi, stack, kind, content);

			if (!s_Tracks.TryGetValue(id, out Track? track) || track.Gear != gi)
			{
				s_Tracks[id] = new Track { Gear = gi, Units = units, Content = content };
				return;
			}

			// A unit count that moved on its own: the amount has to follow it, or a stack of two keeps the weight of
			// the three it used to hold
			if (units != track.Units && Nearly(content, track.Content))
			{
				ApplyUnitsChange(gi, kind, track.Units, units, reason);

				ReadContent(gi, out content);
			}

			track.Units = units;

			if (Nearly(content, track.Content))
			{
				track.PendingContent = content;
				track.PendingSince = 0f;
				return;
			}

			// An amount that moved on its own: something took a part out of the stack
			if (!immediate)
			{
				if (!Nearly(content, track.PendingContent))
				{
					track.PendingContent = content;
					track.PendingSince = Time.unscaledTime;
					return;
				}

				if (Time.unscaledTime - track.PendingSince < SettleSeconds) return;
			}

			if (!Normalize(gi, stack, kind, content, reason)) return;

			ReadContent(gi, out content);

			track.Units = stack.m_Units;
			track.Content = content;
			track.PendingContent = content;
			track.PendingSince = 0f;
		}

		/// <summary>
		/// Records the unit count a stack carries right after a merge, so a write that lands on it afterwards can be
		/// told apart from anything the player did.
		/// </summary>
		/// <remarks>
		/// Called from the merge hook, which runs before the caller gets its hands on the returned item. The carcass
		/// award writes the leftover's share into the calories of that item a moment later, and when the merge happened
		/// the item is this stack. Only food is recorded: a powder or a liquid states the total of the stack, so a merge
		/// on one of those moves the amount with the count and <see cref="ApplyMerge"/> handles it.
		/// </remarks>
		public static void NoteMerged(GearItem? gi)
		{
			if (gi == null) return;
			if (s_Loading) return;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return;

			try
			{
				if (ReadContent(gi, out _) != ContentKind.Food) return;

				s_MergeNotes[stack.GetInstanceID()] = new MergeNote
				{
					Gear = gi,
					Time = Time.unscaledTime,
					Units = stack.m_Units
				};

				if (s_MergeNotes.Count > TrackLimit) s_MergeNotes.Clear();
			}
			catch (Exception e)
			{
				DebugLog.Write($"Merge note failed: {e.Message}");
			}
		}

		/// <summary>
		/// Repairs every stack that took a merge in during one award call, then forgets the notes.
		/// </summary>
		/// <remarks>
		/// The award writes the leftover's share over the calories of whatever the merge handed back, and it does
		/// that after the merge has returned, so nothing observes the write while it happens - only the state it
		/// leaves behind. This runs from the end of the award, which is the first moment that state is readable and
		/// the last moment before the player can touch the stack.
		/// </remarks>
		public static void SettleMergedNotes()
		{
			if (s_MergeNotes.Count == 0) return;

			try
			{
				s_SettlingMerges = true;

				foreach (MergeNote note in new List<MergeNote>(s_MergeNotes.Values))
				{
					GearItem? merged = note.Gear;
					if (merged == null) continue;

					try
					{
						Reconcile(merged, "carcass award", true);
					}
					catch (Exception e)
					{
						DebugLog.Write($"Merge settle failed: {e.Message}");
					}
				}
			}
			finally
			{
				s_SettlingMerges = false;
				s_MergeNotes.Clear();
			}
		}

		/// <summary>
		/// Drops notes that were never read, so a merge into a stack that is not swept does not pile up.
		/// </summary>
		private static void PruneMergeNotes()
		{
			if (s_MergeNotes.Count == 0) return;

			float now = Time.unscaledTime;
			List<int>? stale = null;

			foreach (KeyValuePair<int, MergeNote> entry in s_MergeNotes)
			{
				if (now - entry.Value.Time <= MergeNoteSeconds) continue;

				(stale ??= new List<int>()).Add(entry.Key);
			}

			if (stale == null) return;

			foreach (int key in stale) s_MergeNotes.Remove(key);
		}

		/// <summary>Syncs the stacks a container merge has just changed, used after the game merged something into it</summary>
		/// <remarks>
		/// Only the stack that received the units needs looking at. Every other stack in the container was already in
		/// step when it got there, and asking the store-all button to move thirty items used to run the full repair
		/// over the whole container thirty times. The check that keeps this narrow is two reads and a lookup, so it
		/// costs about as much as walking the list.
		/// </remarks>
		public static void SyncContainer(Container? container)
		{
			if (s_Loading) return;
			if (container == null) return;

			Il2CppSystem.Collections.Generic.List<GearItemObject>? items = container.m_Items;
			if (items == null) return;

			int count = items.Count;

			for (int i = 0; i < count; i++)
			{
				GearItemObject? entry = items[i];
				if (entry == null) continue;

				GearItem? gi = entry.m_GearItem;
				if (gi == null) continue;

				if (!NeedsContainerSync(gi)) continue;

				Reconcile(gi, "container merge", true);

				// A merge raises the count and leaves the amount alone, so a stack that was a part of a unit before
				// it took the units in is only corrected by reading its count back out of that amount
				Settle(gi, "units merged into a part in a container");
			}
		}

		/// <summary>
		/// True when this item is one of ours whose unit count no longer matches what was last repaired.
		/// </summary>
		/// <remarks>
		/// An untracked stack of ours counts as changed: it was never repaired under a track, so the merge that put it
		/// there may be the first thing that gave it a unit count above one. Anything the game or another mod made
		/// stackable has no content of ours to keep in step and is skipped.
		/// </remarks>
		private static bool NeedsContainerSync(GearItem gi)
		{
			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return false;
			if (!AddedStackables.Contains(stack)) return false;

			if (!s_Tracks.TryGetValue(stack.GetInstanceID(), out Track? track)) return true;
			if (track.Gear != gi) return true;

			return track.Units != stack.m_Units;
		}

		/// <summary>Syncs every stack in the player's inventory</summary>
		public static void SyncInventory(string reason)
		{
			if (s_Loading) return;

			Inventory? inventory = GameManager.GetInventoryComponent();
			if (inventory == null) return;

			Il2CppSystem.Collections.Generic.List<GearItemObject>? items = inventory.m_Items;
			if (items == null) return;

			int count = items.Count;

			for (int i = 0; i < count; i++)
			{
				GearItemObject? entry = items[i];
				if (entry == null) continue;

				Reconcile(entry.m_GearItem, reason, true);
			}
		}

		/// <summary>
		/// Periodic sweep over the inventory, which catches every path that changes a stack without telling anyone.
		/// </summary>
		/// <remarks>
		/// Eating, a recipe, a container transfer and a drop all reach the inventory through a different method, and
		/// only some of them can be hooked reliably. Comparing each stack against the amount it was last seen with is
		/// cheap - two reads and a dictionary lookup - and does not depend on knowing which method did it.
		/// The repair itself waits for the amount to settle, so a stack is never split while it is being eaten from.
		/// </remarks>
		public static void IdleCheck()
		{
			if (s_Loading) return;
			if (Time.unscaledTime - s_LastLoadActivity < LoadHoldSeconds) return;
			if (GameManager.IsMainMenuActive()) return;

			CheckWatched();

			Inventory? inventory = GameManager.GetInventoryComponent();
			if (inventory == null) return;

			Il2CppSystem.Collections.Generic.List<GearItemObject>? items = inventory.m_Items;
			if (items == null) return;

			int count = items.Count;

			for (int i = 0; i < count; i++)
			{
				GearItemObject? entry = items[i];
				if (entry == null) continue;

				Reconcile(entry.m_GearItem, "idle check", false);
			}

			// Two stacks of whole units are interchangeable by definition, and the game never joins them on its own
			ConsolidateWholeUnits(inventory);

			PruneMergeNotes();
			PruneTracks();
		}

		/// <summary>
		/// How much of one unit this stack still holds, 1 meaning untouched.
		/// </summary>
		/// <remarks>
		/// Used by the merge rules: a unit that is not whole must not join a stack, because everything the stack
		/// reports is stored once and shared by every unit in it.
		/// </remarks>
		public static float UnitFraction(GearItem? gi)
		{
			if (gi == null) return 1f;

			ContentKind kind = ReadContent(gi, out float content);
			if (kind == ContentKind.None) return 1f;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline)) return 1f;
			if (baseline == null || baseline.UnitContent <= 0f) return 1f;

			float perUnit = content;

			// Powder and liquid keep the total of the stack, food keeps the amount of a single unit
			if (kind != ContentKind.Food)
			{
				int units = Mathf.Max(1, gi.m_StackableItem?.m_Units ?? 1);
				perUnit = content / units;
			}

			return Mathf.Clamp01(perUnit / baseline.UnitContent);
		}

		/// <summary>How long an item that was just created is kept out of every merge</summary>
		/// <remarks>
		/// A harvest builds its portion from the prefab, which starts out as a complete unit, and writes the real yield
		/// a few milliseconds later. For that window the portion looks exactly like something that may join a pile -
		/// and the amount it is handed is a total for the item it was created as, so joining first makes the game write
		/// that total over the pile's own calories. A second is far longer than the write takes and far shorter than
		/// anything a player would notice, and the sweep joins the whole units afterwards anyway.
		/// </remarks>
		private const float FreshSeconds = 1f;

		/// <summary>How long a just created item stays out of the tidy-up pass that merges whole units</summary>
		/// <remarks>
		/// The second above is about the amount, this one is about the item. Consolidating moves units out of one pile
		/// and destroys it, so it must never decide the fate of something that was handed over a moment ago: a carcass,
		/// a craft, a transfer and the split this class makes itself all produce an item whose count looks final long
		/// before the game has finished with it. A rabbit portion that was still sitting on the prefab's own value was
		/// emptied into a pile 1.1 s after it appeared, and whatever the harvest still meant to write into it had no
		/// object left to land on. Ten seconds covers those hand-overs and is still shorter than it takes to walk back
		/// to a container, which is when tidying is worth anything at all.
		/// </remarks>
		private const float ConsolidateGraceSeconds = 10f;

		/// <summary>Items created this session, with the time they appeared</summary>
		private static readonly Dictionary<int, float> s_Fresh = new();

		/// <summary>Records an item as newly created, so no merge can take it in before it holds its own amount</summary>
		internal static void MarkFresh(GearItem? gi)
		{
			if (gi == null) return;

			if (s_Fresh.Count > TrackLimit)
			{
				// Both windows have long expired for anything this old, so the whole table is safe to drop
				PruneFresh();
			}

			s_Fresh[gi.m_InstanceID] = Time.unscaledTime;
		}

		/// <summary>True while an item is still waiting for the amount it was created with</summary>
		internal static bool IsFresh(GearItem? gi)
		{
			if (gi == null) return false;
			if (!s_Fresh.TryGetValue(gi.m_InstanceID, out float created)) return false;

			return Time.unscaledTime - created <= FreshSeconds;
		}

		/// <summary>True while an item was handed over too recently for the tidy-up pass to touch it</summary>
		/// <remarks>
		/// Read instead of removed, because the shorter window above has usually expired by the time this is asked and
		/// dropping the entry there would let the tidy-up in again.
		/// </remarks>
		internal static bool IsNewlyReceived(GearItem? gi)
		{
			if (gi == null) return false;
			if (!s_Fresh.TryGetValue(gi.m_InstanceID, out float created)) return false;

			return Time.unscaledTime - created <= ConsolidateGraceSeconds;
		}

		/// <summary>Drops the timestamps of items that no window can still cover</summary>
		private static void PruneFresh()
		{
			float now = Time.unscaledTime;

			List<int>? stale = null;

			foreach (KeyValuePair<int, float> entry in s_Fresh)
			{
				if (now - entry.Value <= ConsolidateGraceSeconds) continue;

				(stale ??= new List<int>()).Add(entry.Key);
			}

			if (stale == null) return;

			for (int i = 0; i < stale.Count; i++) s_Fresh.Remove(stale[i]);
		}

		/// <summary>True when a single unit of this stack holds more than one unit's worth</summary>
		/// <remarks>
		/// Only food is measured, because only food stores the amount of a single unit in a field the game multiplies
		/// by the count: a powder or a liquid states the total of the stack and is read the other way round.
		/// This is the one shape no stack may keep, whatever count it claims - a portion heavier than a unit has to be
		/// turned into whole units plus a part, see <see cref="Normalize"/>.
		/// </remarks>
		private static bool HoldsMoreThanOneUnit(GearItem? gi)
		{
			if (gi == null) return false;

			ContentKind kind = ReadContent(gi, out float content);
			if (kind != ContentKind.Food) return false;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline)) return false;
			if (baseline == null || baseline.UnitContent <= 0f) return false;

			return content > baseline.UnitContent * (1f + SnapFraction);
		}

		/// <summary>Names a portion heavier than a unit, and where it is sitting</summary>
		/// <remarks>
		/// Reported once per shape rather than once per pass: the numbers are what tells the two writers apart - a
		/// merge that raised the count of a part, and a yield that was divided across the count it landed on - so the
		/// count is part of the key.
		/// </remarks>
		private static void ReportOverfull(GearItem gi, StackableItem stack, ContentKind kind, float content)
		{
			if (kind != ContentKind.Food) return;
			if (content <= 0f) return;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline)) return;
			if (baseline == null || baseline.UnitContent <= 0f) return;
			if (content <= baseline.UnitContent * (1f + SnapFraction)) return;

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;

			ReportOnce($"overfull:{name}:{stack.m_Units}", $"Stack content: {name} holds "
				+ $"{content / baseline.UnitContent:F2} units' worth in {stack.m_Units} unit(s), {Where(gi)} "
				+ $"[{Audit(gi, kind)}]");
		}

		/// <summary>Where an item is, in the words the split gate uses</summary>
		private static string Where(GearItem gi)
		{
			if (gi.m_InPlayerInventory) return "in the bag";
			if (gi.m_IsInSatchel) return "in the satchel";

			Container? home = HomeContainer(gi);
			if (home != null) return $"in {(string.IsNullOrEmpty(home.name) ? "a container" : home.name)}";

			return "outside every sweep";
		}

		public static float ToKilograms(ItemWeight weight)
		{
			return weight / ItemWeight.FromKilograms(1f);
		}

		/// <summary>
		/// The amount one whole unit of this prefab is made with, or 0 when nothing is known about it.
		/// </summary>
		/// <remarks>
		/// Taken from the prefab rather than from the item, which matters for anything that reads it back to work out
		/// how many units a remaining amount stands for: an item that has already been topped up or drawn from holds
		/// a per unit figure that drifted with it, and dividing by that number repeats the drift instead of
		/// correcting it.
		/// </remarks>
		public static float UnitContentOfPrefab(GearItem? gi)
		{
			if (gi == null) return 0f;

			ContentKind kind = ReadContent(gi, out float _);
			if (kind == ContentKind.None) return 0f;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline)) return 0f;

			return baseline == null ? 0f : baseline.UnitContent;
		}

		public static ItemWeight FromKilograms(float kilograms)
		{
			return ItemWeight.FromKilograms(kilograms);
		}

		public static float ToLiters(ItemLiquidVolume volume)
		{
			return volume / ItemLiquidVolume.FromLiters(1f);
		}

		/// <summary>How much of the container is still filled, 1 meaning untouched</summary>
		public static float FillRatio(LiquidItem? liquid)
		{
			if (liquid == null) return 1f;
			if (liquid.m_LiquidCapacity == ItemLiquidVolume.Zero) return 1f;

			return liquid.m_Liquid / liquid.m_LiquidCapacity;
		}

		/// <summary>Reads the amount a stack holds, whichever component carries it</summary>
		private static ContentKind ReadContent(GearItem gi, out float content)
		{
			content = 0f;

			PowderItem? powder = gi.m_PowderItem;
			if (powder != null)
			{
				content = ToKilograms(powder.m_Weight);
				return ContentKind.Powder;
			}

			LiquidItem? liquid = gi.m_LiquidItem;
			if (liquid != null)
			{
				content = ToLiters(liquid.m_Liquid);
				return ContentKind.Liquid;
			}

			FoodItem? food = gi.m_FoodItem;
			if (food != null)
			{
				content = food.m_CaloriesRemaining;
				return ContentKind.Food;
			}

			return ContentKind.None;
		}

		private static float ReadLimit(GearItem gi, ContentKind kind)
		{
			switch (kind)
			{
				case ContentKind.Powder:
					return gi.m_PowderItem == null ? 0f : ToKilograms(gi.m_PowderItem.m_WeightLimit);

				case ContentKind.Liquid:
					return gi.m_LiquidItem == null ? 0f : ToLiters(gi.m_LiquidItem.m_LiquidCapacity);

				default:
					return 0f;
			}
		}

		/// <summary>
		/// True when the amount in the stack is exactly what its unit count says it should be.
		/// </summary>
		private static bool IsInStep(GearItem gi, StackableItem stack, ContentKind kind, float content)
		{
			if (kind == ContentKind.None) return true;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline)) return true;
			if (baseline == null || baseline.UnitContent <= 0f) return true;

			int units = Mathf.Max(1, stack.m_Units);

			// Food keeps one unit's worth, so a stack is in step as long as that one unit is whole
			float expected = kind == ContentKind.Food ? baseline.UnitContent : baseline.UnitContent * units;

			return Nearly(content, expected);
		}

		/// <summary>
		/// Scales the amount of a stack to a new unit count.
		/// </summary>
		/// <remarks>
		/// Only powder and liquid are scaled: they are the two components that hold the total of the stack.
		/// Food and plain gear already describe a single unit, and the game multiplies that by the count itself.
		/// </remarks>
		private static void ApplyUnitsChange(GearItem gi, ContentKind kind, int fromUnits, int toUnits, string reason)
		{
			if (fromUnits <= 0) return;

			float ratio = (float)toUnits / fromUnits;
			if (Mathf.Abs(ratio - 1f) < 0.001f) return;

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;
			float before = 0f;
			float after = 0f;

			switch (kind)
			{
				case ContentKind.Powder:
				{
					PowderItem? powder = gi.m_PowderItem;
					if (powder == null) return;

					before = ToKilograms(powder.m_Weight);
					after = before * ratio;

					powder.m_Weight = FromKilograms(after);
					ResizeLimit(gi, kind, toUnits, after);

					break;
				}

				case ContentKind.Liquid:
				{
					LiquidItem? liquid = gi.m_LiquidItem;
					if (liquid == null) return;

					before = ToLiters(liquid.m_Liquid);
					after = before * ratio;

					liquid.m_Liquid = ItemLiquidVolume.FromLiters(after);
					ResizeLimit(gi, kind, toUnits, after);

					break;
				}

				default:
					// Food and plain gear hold a single unit's worth, so there is nothing to scale
					return;
			}

			DebugLog.Write($"Stack content: {name} {fromUnits} -> {toUnits} units, "
				+ $"{Describe(before, after, kind)} ({reason}) [{Audit(gi, kind)}]");
		}

		/// <summary>
		/// Shrinks or grows the powder limit or liquid capacity to match a new unit count.
		/// </summary>
		/// <remarks>
		/// Both limits describe one unit and are not saved, so they have to be rebuilt from the recorded baseline.
		/// Leaving a raised capacity behind after the units that needed it are gone makes the game see a half empty
		/// container, and a half empty container is refused as a merge target.
		/// </remarks>
		private static void ResizeLimit(GearItem gi, ContentKind kind, int units, float content)
		{
			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;
			if (!s_Baselines.TryGetValue(name, out Baseline? baseline)) return;
			if (baseline.UnitLimit <= 0f) return;

			float limit = Mathf.Max(baseline.UnitLimit * units, content);

			if (kind == ContentKind.Powder && gi.m_PowderItem != null)
			{
				gi.m_PowderItem.m_WeightLimit = FromKilograms(limit);
			}
			else if (kind == ContentKind.Liquid && gi.m_LiquidItem != null)
			{
				gi.m_LiquidItem.m_LiquidCapacity = ItemLiquidVolume.FromLiters(limit);
			}
		}

		/// <summary>
		/// Joins the stacks of one item that hold nothing but whole units.
		/// </summary>
		/// <remarks>
		/// The game merges only when an item is added to the inventory, and it merges that item into a stack: two
		/// stacks that already sit in the bag are never combined. A harvested portion carries its own weight in its
		/// calories, so it matches no existing stack and lands as a stack of its own, and the repair then splits it
		/// into whole units plus a leftover. Eight rabbits left eight stacks of one unit each and nothing ever joined
		/// them. Whole units of one prefab are identical, so joining them moves a count and nothing else.
		/// </remarks>
		private static void ConsolidateWholeUnits(Inventory inventory)
		{
			if (!FoodStackingRules.IsEnabled) return;

			Il2CppSystem.Collections.Generic.List<GearItemObject>? items = inventory.m_Items;
			if (items == null) return;

			int count = items.Count;
			if (count < 2) return;

			// A bag holds at most a handful of stacks of one kind, so a plain list per name is enough
			Dictionary<string, List<GearItem>> keepers = new Dictionary<string, List<GearItem>>();
			List<PendingMerge> merged = new List<PendingMerge>();

			for (int i = 0; i < count; i++)
			{
				GearItemObject? entry = items[i];
				if (entry == null) continue;

				GearItem? gi = entry.m_GearItem;
				if (!IsConsolidatable(gi)) continue;

				string name = CommonUtilities.NormalizeName(gi!.name) ?? string.Empty;
				if (name.Length == 0) continue;

				if (!keepers.TryGetValue(name, out List<GearItem>? bucket))
				{
					bucket = new List<GearItem>();
					keepers[name] = bucket;
				}

				GearItem? keeper = FindKeeper(bucket, gi);

				if (keeper == null)
				{
					bucket.Add(gi);
					continue;
				}

				int units = gi.m_StackableItem == null ? 0 : gi.m_StackableItem.m_Units;

				if (!MoveUnits(keeper, gi)) continue;

				merged.Add(new PendingMerge { Keeper = keeper, Emptied = gi, Units = units });
			}

			// The list must not change while it is being walked, so the empty shells go last
			for (int i = 0; i < merged.Count; i++)
			{
				Discard(merged[i], inventory);
			}
		}

		/// <summary>One merge that has been counted but not yet made permanent, so it can still be undone</summary>
		private sealed class PendingMerge
		{
			internal GearItem Keeper = null!;
			internal GearItem Emptied = null!;
			internal int Units;
		}

		/// <summary>True for a stack this mod keeps in step that holds nothing but whole units</summary>
		private static bool IsConsolidatable(GearItem? gi)
		{
			if (gi == null) return false;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return false;
			if (stack.m_Units <= 0) return false;
			if (!FoodStackingRules.IsOwnStack(gi)) return false;

			// Only the items whose weight follows what they hold; gear the game stacks on its own keeps its own rules
			if (ReadContent(gi, out _) == ContentKind.None) return false;

			// A portion that is still waiting for its yield must not be emptied into a pile either, and one that was
			// handed over a moment ago is left alone for longer: see ConsolidateGraceSeconds
			if (IsNewlyReceived(gi)) return false;

			// The item a running meal is paying against must keep its identity: merging it away would empty the item
			// the eat action holds and move the payment onto whatever it merged into
			if (IsMealSubject(gi)) return false;

			// A part describes one unit and has to stay on its own
			return !FoodStackingRules.IsPartialUnit(gi);
		}

		/// <summary>True for the item the running eat action is paying against</summary>
		private static bool IsMealSubject(GearItem? gi)
		{
			if (gi == null) return false;

			try
			{
				PlayerManager player = GameManager.GetPlayerManagerComponent();
				if (player == null) return false;

				return player.m_FoodItemEaten == gi;
			}
			catch
			{
				return false;
			}
		}

		/// <summary>The first stack in the bucket this one can join, or null when it needs a bucket of its own</summary>
		private static GearItem? FindKeeper(List<GearItem> bucket, GearItem gi)
		{
			for (int i = 0; i < bucket.Count; i++)
			{
				GearItem keeper = bucket[i];
				if (keeper == null) continue;
				if (IsMealSubject(keeper)) continue;
				if (!FoodStackingRules.AreInterchangeable(gi, keeper)) continue;
				if (!FreshEnough(keeper, gi)) continue;

				return keeper;
			}

			return null;
		}

		/// <summary>Two units only share a stack when their freshness is inside the limit the stack itself allows</summary>
		private static bool FreshEnough(GearItem keeper, GearItem other)
		{
			try
			{
				StackableItem? stack = keeper.m_StackableItem;

				// The game falls back to five percent when a prefab leaves the field empty; food is created with ten
				float limit = stack == null ? 10f : stack.m_StackConditionDifferenceConstraint;
				if (limit <= 0f) limit = 10f;

				float difference = Math.Abs(keeper.GetNormalizedCondition() - other.GetNormalizedCondition()) * 100f;

				return difference <= limit;
			}
			catch
			{
				return false;
			}
		}

		/// <summary>Adds the units of <paramref name="other"/> to <paramref name="keeper"/>, leaving the count in step</summary>
		private static bool MoveUnits(GearItem keeper, GearItem other)
		{
			StackableItem? keepStack = keeper.m_StackableItem;
			StackableItem? otherStack = other.m_StackableItem;

			if (keepStack == null || otherStack == null) return false;

			int units = otherStack.m_Units;
			if (units <= 0) return false;

			try
			{
				keepStack.m_Units += units;

				if (keepStack.m_ShareStackWithGear == null)
				{
					keepStack.m_ShareStackWithGear = Array.Empty<StackableItem>();
				}
			}
			catch (Exception e)
			{
				DebugLog.Write($"Consolidate: {other.name} could not join {keeper.name}, {e.Message}");
				return false;
			}

			ReadContent(keeper, out float content);

			s_Tracks[keepStack.GetInstanceID()] = new Track
			{
				Gear = keeper,
				Units = keepStack.m_Units,
				Content = content
			};

			string name = CommonUtilities.NormalizeName(keeper.name) ?? string.Empty;
			DebugLog.Write($"Consolidate: {name} took {units} whole unit(s), now holds {keepStack.m_Units}");

			return true;
		}

		/// <summary>Removes an emptied stack from the bag and destroys it, undoing the merge if it cannot leave</summary>
		/// <remarks>
		/// The count already moved by the time this runs, so a stack that cannot be taken out of the bag has to give its
		/// units back: leaving both would hold the same units twice, which is worse than never consolidating.
		/// </remarks>
		private static void Discard(PendingMerge merge, Inventory inventory)
		{
			GearItem gi = merge.Emptied;
			if (gi == null) return;

			StackableItem? stack = gi.m_StackableItem;
			if (stack != null) s_Tracks.Remove(stack.GetInstanceID());

			try
			{
				inventory.RemoveGear(gi.gameObject, true);
			}
			catch (Exception e)
			{
				TakeBack(merge);
				DebugLog.Write($"Consolidate: an emptied stack stayed in the bag, {e.Message}");
				return;
			}

			try
			{
				UnityEngine.Object.Destroy(gi.gameObject);
			}
			catch (Exception e)
			{
				DebugLog.Write($"Consolidate: an emptied stack could not be destroyed, {e.Message}");
			}
		}

		/// <summary>Puts the units of a merge that could not be finished back where they came from</summary>
		private static void TakeBack(PendingMerge merge)
		{
			try
			{
				GearItem? keeper = merge.Keeper;
				if (keeper == null) return;

				StackableItem? stack = keeper.m_StackableItem;
				if (stack == null) return;

				// Writing the count goes through the patched setter, which scales a powder or a liquid back down
				stack.m_Units = Mathf.Max(0, stack.m_Units - merge.Units);

				ReadContent(keeper, out float content);

				s_Tracks[stack.GetInstanceID()] = new Track
				{
					Gear = keeper,
					Units = stack.m_Units,
					Content = content
				};
			}
			catch (Exception e)
			{
				DebugLog.Write($"Consolidate: a merge could not be undone, {e.Message}");
			}
		}

		/// <summary>
		/// Undoes a merge that took a part in and then had the part's share written over the whole stack.
		/// </summary>
		/// <remarks>
		/// The carcass award hands its meat over one whole unit at a time and then writes the leftover's share into the
		/// calories of whatever the award call returned. When that call merged, the returned item is the stack that
		/// took the unit, so a stack of three whole units ends up stating three quarters of a unit instead of a full
		/// one. Food states one unit's worth and the game multiplies it by the count, so a stack of three then describes
		/// barely more than two units while claiming three, and the split that follows keeps the whole part of that
		/// number and hands the rest out as a piece. The unit is divided away, never destroyed.
		/// The part is handed back with the share it arrived with, so nothing moves between the two items and the stack
		/// keeps exactly the whole units it earned.
		/// </remarks>
		/// <returns><c>true</c> when the stack was put back in step and the caller has nothing left to do.</returns>
		private static bool RepairSplitMerge(GearItem gi, StackableItem stack, ContentKind kind, Baseline baseline,
			int noteUnits, float share, string reason, out int keptUnits)
		{
			// The note records the count after the merge. Anything below two means the count no longer shows a stack
			// that can hold whole units, so the note is stale and the caller's own repair should run instead.
			int whole = Mathf.Max(1, noteUnits - 1);

			keptUnits = whole;

			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;

			if (!gi.m_InPlayerInventory && !gi.m_IsInSatchel && HomeContainer(gi) == null)
			{
				ReportOnce($"merge-away:{name}", $"Stack content: {name} took a part in outside the inventory, the "
					+ "repair waits until it is picked up");

				return false;
			}

			GearItem? part = null;

			try
			{
				part = gi.InstantiateStackable(1);
			}
			catch (Exception e)
			{
				ReportOnce($"merge-split-error:{name}", $"Stack content: the part {name} took in could not be handed "
					+ $"back: {e.Message}");
			}

			if (part == null || part.m_StackableItem == null)
			{
				if (part != null) UnityEngine.Object.Destroy(part.gameObject);

				// The count still has to come back down: leaving the count high over the share of one unit is the state
				// the split below turns into a missing unit
				stack.m_Units = whole;
				SetWholeUnits(gi, kind, baseline, whole);

				Main.Logger.Log($"Stack content: {name} kept {whole} whole units but the {share:F2} unit part it took "
					+ "in could not be handed back, please report this with the log", FlaggedLoggingLevel.Always);

				return true;
			}

			StackableItem partStack = part.m_StackableItem;

			if (!AddedStackables.Contains(partStack)) AddedStackables.Register(partStack);

			partStack.m_Units = 1;
			SetPartialUnit(part, kind, baseline, share);

			stack.m_Units = whole;
			SetWholeUnits(gi, kind, baseline, whole);

			s_Tracks[partStack.GetInstanceID()] = new Track
			{
				Gear = part,
				Units = 1,
				Content = baseline.UnitContent * share
			};

			StripPartComponent(part, partStack);

			Container? home = HomeContainer(gi);

			if (home != null)
			{
				PlaceInContainer(part, home);
			}
			else
			{
				PlaceInInventory(part, gi);
			}

			DebugLog.Write($"Stack content: {name} took a {share:F2} unit part in and the share was written over its "
				+ $"calories, put back to {whole} whole units plus one {DescribePartial(share, baseline, kind)} piece "
				+ $"({reason}) [{Audit(gi, kind)}]");

			return true;
		}

		/// <summary>
		/// Rebuilds a stack from the amount it holds: whole units stay in it, whatever is left over becomes its own unit.
		/// </summary>
		/// <returns>
		/// <c>true</c> when the stack is in a state the caller can record, <c>false</c> when the repair has to be
		/// retried later - a stack with nowhere to put the leftover (on the ground, held by a curing box) cannot be
		/// split.
		/// </returns>
		private static bool Normalize(GearItem gi, StackableItem stack, ContentKind kind, float content, string reason)
		{
			if (kind == ContentKind.None) return true;

			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline))
			{
				baseline = EnsureBaseline(gi, stack, kind, content);
			}

			if (baseline == null || baseline.UnitContent <= 0f) return true;

			// Food states the amount of a single unit, the other two state the total of the stack
			int unitsBefore = stack.m_Units;
			float totalUnits = TotalUnits(kind, unitsBefore, content, baseline.UnitContent);

			// A stack of one is allowed to be a part - that is exactly what the game hands out after a bite - but only
			// up to one unit's worth. A heavier piece is not a part of a unit at all: a carcass hands out 1.5 kg as one
			// item, and letting it through whole is what left a two unit stack of 0.75 kg portions in its place.
			// Only food is judged here: a powder or a liquid states the total of the stack, so one bag holding several
			// kilos is described by Clamp and RebuildFromAmount, not by this.
			if (unitsBefore < 2 && (kind != ContentKind.Food || totalUnits <= 1f + SnapFraction)) return true;

			if (totalUnits <= Epsilon) return true;

			int whole = Mathf.FloorToInt(totalUnits + 0.001f);
			float partial = totalUnits - whole;

			// Anything that is off by less than a rounding error counts as a whole unit
			if (partial >= 1f - SnapFraction)
			{
				whole++;
				partial = 0f;
			}
			else if (partial <= SnapFraction)
			{
				// The last mouthful is not worth a piece of its own
				partial = 0f;
			}

			// A stack of several units holding less than one was never a legitimate stack: a part is what a single
			// unit looks like after a bite, not a pile of them. It is taken apart into one piece per unit instead of
			// being collapsed to one, which was the same repair with two of its three inputs thrown away - the count
			// and, once, eleven pies: the amount field is shared by every unit, so a stack that is being eaten from
			// passes through this line, and the collapse answered a momentary reading by deleting the count.
			if (whole < 1)
			{
				if (stack.m_Units <= 1) return true;

				return Unstack(gi, stack, kind, baseline, content, totalUnits, reason);
			}

			if (partial <= Epsilon)
			{
				// Whole units, just not the number the stack claims. Nothing has to be split, only recounted.
				if (whole == stack.m_Units) return true;

				SetWholeUnits(gi, kind, baseline, whole);
				stack.m_Units = whole;

				DebugLog.Write($"Stack content: {name} now holds {whole} whole units instead of {totalUnits:F2} "
					+ $"({reason})");

				return true;
			}

			// The leftover has to go somewhere. A stack in a container puts it in that same container; anything else -
			// dropped on the ground, held by a curing box - is left exactly as it is and retried once the player picks
			// it up.
			Container? home = HomeContainer(gi);

			if (!gi.m_InPlayerInventory && !gi.m_IsInSatchel && home == null)
			{
				ReportOnce($"away:{name}", $"Stack split: {name} holds {totalUnits:F2} units but is not in the player "
					+ "inventory, the split waits until it is");

				return false;
			}

			GearItem? part = null;

			try
			{
				part = gi.InstantiateStackable(1);
			}
			catch (Exception e)
			{
				ReportOnce($"split-error:{name}", $"Stack split failed for {name}: {e.Message}");
				return true;
			}

			if (part == null || part.m_StackableItem == null)
			{
				if (part != null) UnityEngine.Object.Destroy(part.gameObject);

				ReportOnce($"split-null:{name}", $"Stack split failed for {name}: the game returned no copy");
				return true;
			}

			StackableItem partStack = part.m_StackableItem;

			// The copy carries a copy of the component, which nothing has registered yet
			if (!AddedStackables.Contains(partStack)) AddedStackables.Register(partStack);

			partStack.m_Units = 1;
			SetPartialUnit(part, kind, baseline, partial);

			SetWholeUnits(gi, kind, baseline, whole);
			stack.m_Units = whole;

			ReadContent(gi, out float kept);
			ReadContent(part, out float partContent);

			// Both halves are read back before the part is handed over. The amount is a plain field, but the count is
			// written through a setter the game also uses, and a split that invents or drops food is worse than one
			// that never ran - so the whole split is undone when the two do not add up.
			float expected = totalUnits * baseline.UnitContent;
			float actual = kind == ContentKind.Food ? kept * stack.m_Units + partContent : kept + partContent;

			if (!Nearly(actual, expected))
			{
				Restore(gi, stack, kind, unitsBefore, content, baseline);
				UnityEngine.Object.Destroy(part.gameObject);

				Main.Logger.Log($"Stack split: {name} would have turned {expected:F3} of content into {actual:F3}, "
					+ "so the split was undone - please report this with the log", FlaggedLoggingLevel.Always);

				return true;
			}

			s_Tracks[partStack.GetInstanceID()] = new Track { Gear = part, Units = 1, Content = partContent };

			// The copy carries the component of the stack it came from. A part is not a stack, and leaving it attached
			// is what let a sorter pour it into a pile as one whole unit before the next sweep could look at it
			StripPartComponent(part, partStack);

			if (home != null)
			{
				PlaceInContainer(part, home);
			}
			else
			{
				PlaceInInventory(part, gi);
			}

			DebugLog.Write($"Stack split: {name} held {totalUnits:F2} units worth, now {whole} full units plus one "
				+ $"{DescribePartial(partial, baseline, kind)} piece ({reason}) [{Audit(gi, kind)}]");

			return true;
		}

		/// <summary>
		/// Takes a stack that holds less than one unit apart into one piece per unit.
		/// </summary>
		/// <remarks>
		/// Writing the count to one was the same repair with the count thrown away: it keeps every calorie but deletes
		/// the units, and the amount is stored once for the whole stack, so a stack that is being eaten from - or one
		/// that was damaged by an older build - paid for a momentary reading with real items. No state the game can
		/// describe is reached by leaving it alone either, so the pile is split instead: each piece holds its share,
		/// which for food is the amount the stack already states per unit and for a powder or a liquid is divided out.
		/// </remarks>
		/// <returns><c>true</c> when the stack is in a state the caller can record, <c>false</c> when it has nowhere
		/// to put the pieces yet.</returns>
		private static bool Unstack(GearItem gi, StackableItem stack, ContentKind kind, Baseline baseline, float content,
			float totalUnits, string reason)
		{
			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;
			int units = stack.m_Units;

			// A pile of hundreds is not worth a frame-long burst of instantiates, and no legitimate state reaches this
			// line with that count: it is either a save written by an older build or a stack mid-repair. Leave it and
			// say so once rather than stall the game.
			if (units > UnstackLimit)
			{
				ReportOnce($"unstack-capped:{name}", $"Stack unstack: {name} holds {totalUnits:F2} units over {units}, "
					+ "too many pieces to split, left as it is");

				return true;
			}

			Container? home = HomeContainer(gi);

			if (!gi.m_InPlayerInventory && !gi.m_IsInSatchel && home == null)
			{
				ReportOnce($"unstack-away:{name}", $"Stack unstack: {name} holds {totalUnits:F2} units over {units} "
					+ "but is not in the player inventory, the split waits until it is");

				return false;
			}

			float piece = kind == ContentKind.Food ? content : content / units;
			float fraction = Mathf.Clamp01(piece / baseline.UnitContent);

			List<GearItem> parts = new List<GearItem>();

			for (int i = 1; i < units; i++)
			{
				GearItem? part = null;

				try
				{
					part = gi.InstantiateStackable(1);
				}
				catch (Exception e)
				{
					part = null;
					ReportOnce($"unstack-error:{name}", $"Stack unstack failed for {name}: {e.Message}");
				}

				if (part == null || part.m_StackableItem == null)
				{
					if (part != null) UnityEngine.Object.Destroy(part.gameObject);

					foreach (GearItem made in parts) UnityEngine.Object.Destroy(made.gameObject);

					return true;
				}

				StackableItem partStack = part.m_StackableItem;

				if (!AddedStackables.Contains(partStack)) AddedStackables.Register(partStack);

				partStack.m_Units = 1;
				SetPartialUnit(part, kind, baseline, fraction);

				try
				{
					part.m_CurrentHP = gi.m_CurrentHP;
				}
				catch (Exception)
				{
				}

				parts.Add(part);
			}

			// The stack itself keeps one piece, so the count and the total are both split evenly
			SetPartialUnit(gi, kind, baseline, fraction);
			stack.m_Units = 1;

			foreach (GearItem part in parts)
			{
				StackableItem? partStack = part.m_StackableItem;
				if (partStack == null) continue;

				s_Tracks[partStack.GetInstanceID()] = new Track { Gear = part, Units = 1, Content = piece };

				// A piece is not a stack; leaving the component attached is what lets a sorter pour it into a pile
				if (kind == ContentKind.Food) StripPartComponent(part, partStack);

				if (home != null)
				{
					PlaceInContainer(part, home);
				}
				else
				{
					PlaceInInventory(part, gi);
				}
			}

			DebugLog.Write($"Stack unstack: {name} held {totalUnits:F2} units over {units}, now {units} pieces of "
				+ $"{DescribePartial(fraction, baseline, kind)} ({reason}) [{Audit(gi, kind)}]");

			return true;
		}

		/// <summary>
		/// Hands a meal one unit of its own instead of the stack it was started from.
		/// </summary>
		/// <remarks>
		/// A stack states its amount once and the game multiplies it by the count, so a meal paid against a stack lowers
		/// the reading of every unit at the same time, and the count is settled by native code no hook can see. Vanilla
		/// hides this by settling the whole meal at progress 1 in a single write; a presentation that pays it out over
		/// ten seconds shows the pile shrinking, and a repair pass inside that window reads the half paid amount as a
		/// stack holding less than one unit. Handing the meal a single unit restores the state the game is written for:
		/// the stack is untouched, the meal is paid by the piece, and the piece is destroyed at the end of it.
		/// </remarks>
		/// <returns><c>true</c> when the item to eat was replaced by a single unit.</returns>
		internal static bool TryHandOneUnitToMeal(ref GearItem? gi, string reason)
		{
			if (s_Loading) return false;
			if (gi == null) return false;

			StackableItem? stack = gi.m_StackableItem;
			if (stack == null) return false;

			int units = stack.m_Units;
			if (units <= 1) return false;

			// Only food is eaten a unit at a time; a powder or a liquid keeps the total of the stack and is drunk or
			// used by amount, so splitting one out would invent a container that was never there
			ContentKind kind = ReadContent(gi, out float content);
			if (kind != ContentKind.Food) return false;

			if (!TryGetBaseline(gi, kind, out Baseline? baseline) || baseline == null || baseline.UnitContent <= 0f)
				return false;

			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;
			float share = Mathf.Clamp01(content / baseline.UnitContent);

			GearItem? part = null;

			try
			{
				part = gi.InstantiateStackable(1);
			}
			catch (Exception e)
			{
				ReportOnce($"meal-error:{name}", $"Meal split failed for {name}: {e.Message}");
				return false;
			}

			if (part == null || part.m_StackableItem == null)
			{
				if (part != null) UnityEngine.Object.Destroy(part.gameObject);

				ReportOnce($"meal-null:{name}", $"Meal split failed for {name}: the game returned no copy");
				return false;
			}

			StackableItem partStack = part.m_StackableItem;

			if (!AddedStackables.Contains(partStack)) AddedStackables.Register(partStack);

			partStack.m_Units = 1;
			SetPartialUnit(part, kind, baseline, share);

			// The copy is built from the prefab, not from the stack, so without this the meal would eat a piece with
			// the freshness of a brand new one while the stack it came out of may well be half rotten
			try
			{
				part.m_CurrentHP = gi.m_CurrentHP;
			}
			catch (Exception e)
			{
				DebugLog.Write($"Meal split: {name} could not carry the condition over: {e.Message}");
			}

			stack.m_Units = units - 1;

			// Both halves are read back before the meal starts. A meal that eats the wrong amount is worse than one
			// that eats from the stack the old way, so the split is undone when the piece does not carry the amount
			ReadContent(gi, out float kept);
			ReadContent(part, out float partContent);

			if (!Nearly(kept, content) || !Nearly(partContent, content))
			{
				Restore(gi, stack, kind, units, content, baseline);
				UnityEngine.Object.Destroy(part.gameObject);

				Main.Logger.Log($"Meal split: {name} would have eaten a piece holding {partContent:F2} instead of "
					+ $"{content:F2}, so the split was undone - please report this with the log",
					FlaggedLoggingLevel.Always);

				return false;
			}

			s_Tracks[partStack.GetInstanceID()] = new Track { Gear = part, Units = 1, Content = partContent };

			// The stack is recorded as seen so the next sweep does not read the meal's own split as a repair it missed
			s_Tracks[stack.GetInstanceID()] = new Track { Gear = gi, Units = stack.m_Units, Content = kept };

			PlaceInInventory(part, gi);

			DebugLog.Write($"Meal split: {name} took one of {units} units for the meal ({reason}) "
				+ $"[units={stack.m_Units} cal={partContent:F2}/{baseline.UnitContent:F2}]");

			gi = part;
			return true;
		}

		/// <summary>The number of units a stack's amount is worth, the partial last unit included</summary>
		/// <remarks>
		/// A powder or a liquid keeps the total of the whole stack in one field, so the amount is divided by one unit.
		/// Food keeps the amount of a single unit, which the game multiplies by the count itself, so that count has to
		/// be applied here as well - applied once, a stack of two half eaten pieces reads as one and a half pieces, and
		/// the half that is missing is then split off as real food that was never there.
		/// </remarks>
		private static float TotalUnits(ContentKind kind, int units, float content, float unitContent)
		{
			if (unitContent <= 0f) return 0f;

			float share = content / unitContent;

			// A stack that states the total of all its units is recognised by that total matching the count exactly:
			// a single unit cannot hold more than one, so nothing else produces this ratio
			if (kind != ContentKind.Food) return share;

			return share > 1f && Nearly(share, units) ? share : share * units;
		}

		/// <summary>Puts a stack back to the amount and count it had before a repair was attempted</summary>
		private static void Restore(GearItem gi, StackableItem stack, ContentKind kind, int units, float content,
			Baseline baseline)
		{
			switch (kind)
			{
				case ContentKind.Powder:
					if (gi.m_PowderItem != null) gi.m_PowderItem.m_Weight = FromKilograms(content);
					break;

				case ContentKind.Liquid:
					if (gi.m_LiquidItem != null) gi.m_LiquidItem.m_Liquid = ItemLiquidVolume.FromLiters(content);
					break;

				case ContentKind.Food:
					if (gi.m_FoodItem != null) gi.m_FoodItem.m_CaloriesRemaining = content;

					// A food item always carries the weight of one whole unit, see SetPartialUnit
					gi.WeightKG = FromKilograms(baseline.UnitWeightKg);
					break;
			}

			ResizeLimit(gi, kind, units, content);

			stack.m_Units = units;
		}

		/// <summary>Fills a stack with the amount every unit in it needs</summary>
		/// <remarks>
		/// Only food gets its weight written here. A powder or a liquid derives its weight from the amount it holds, so
		/// stamping the nominal weight of a bag onto it would add that weight on top of the amount - a stack of three
		/// bags of flour would report three bags of flour plus three kilos of tins. Saving would keep that number too.
		/// </remarks>
		private static void SetWholeUnits(GearItem gi, ContentKind kind, Baseline baseline, int units)
		{
			// Powder and liquid store the total of the stack, food stores the amount of a single unit
			float amount = kind == ContentKind.Food ? baseline.UnitContent : baseline.UnitContent * units;

			switch (kind)
			{
				case ContentKind.Powder:
					if (gi.m_PowderItem != null)
					{
						gi.m_PowderItem.m_Weight = FromKilograms(amount);

						if (baseline.UnitLimit > 0f)
						{
							gi.m_PowderItem.m_WeightLimit = FromKilograms(Mathf.Max(baseline.UnitLimit * units, amount));
						}
					}
					return;

				case ContentKind.Liquid:
					if (gi.m_LiquidItem != null)
					{
						gi.m_LiquidItem.m_Liquid = ItemLiquidVolume.FromLiters(amount);

						if (baseline.UnitLimit > 0f)
						{
							gi.m_LiquidItem.m_LiquidCapacity = ItemLiquidVolume.FromLiters(Mathf.Max(baseline.UnitLimit * units, amount));
						}
					}
					return;

				case ContentKind.Food:
					if (gi.m_FoodItem != null) gi.m_FoodItem.m_CaloriesRemaining = amount;
					break;
			}

			// A plain gear item states the weight of one unit, and the game multiplies it by the unit count itself
			gi.WeightKG = FromKilograms(baseline.UnitWeightKg);
		}

		/// <summary>Carries the amount a stack holds from one unit count to another</summary>
		/// <remarks>
		/// Food states the amount of a single unit and the game multiplies that by the count itself, so only the
		/// weight needs putting back. A powder or a liquid states the total of the whole stack, so that total has to
		/// follow the count or every unit but the first would be unaccounted for.
		/// </remarks>
		private static void ScaleTo(GearItem gi, ContentKind kind, Baseline baseline, float content, int from, int to)
		{
			float perUnit = content / Mathf.Max(1, from);

			switch (kind)
			{
				case ContentKind.Powder:
					if (gi.m_PowderItem != null)
					{
						float amount = perUnit * to;

						gi.m_PowderItem.m_Weight = FromKilograms(amount);

						if (baseline.UnitLimit > 0f)
						{
							gi.m_PowderItem.m_WeightLimit = FromKilograms(Mathf.Max(baseline.UnitLimit * to, amount));
						}
					}
					return;

				case ContentKind.Liquid:
					if (gi.m_LiquidItem != null)
					{
						float amount = perUnit * to;

						gi.m_LiquidItem.m_Liquid = ItemLiquidVolume.FromLiters(amount);

						if (baseline.UnitLimit > 0f)
						{
							gi.m_LiquidItem.m_LiquidCapacity = ItemLiquidVolume.FromLiters(Mathf.Max(baseline.UnitLimit * to, amount));
						}
					}
					return;
			}

			// A food item states the weight of one whole unit; a plain one writes it the same way
			gi.WeightKG = FromKilograms(baseline.UnitWeightKg);
		}

		/// <summary>Fills a single, partly used unit</summary>
		/// <remarks>
		/// The capacity and limit stay at one full unit: that is what makes the game - and the merge rules here - see
		/// a container that is only partly full and keep it out of a stack of full ones.
		/// </remarks>
		private static void SetPartialUnit(GearItem gi, ContentKind kind, Baseline baseline, float fraction)
		{
			float amount = baseline.UnitContent * fraction;

			switch (kind)
			{
				case ContentKind.Powder:
					if (gi.m_PowderItem != null)
					{
						gi.m_PowderItem.m_Weight = FromKilograms(amount);

						if (baseline.UnitLimit > 0f) gi.m_PowderItem.m_WeightLimit = FromKilograms(baseline.UnitLimit);
					}
					return;

				case ContentKind.Liquid:
					if (gi.m_LiquidItem != null)
					{
						gi.m_LiquidItem.m_Liquid = ItemLiquidVolume.FromLiters(amount);

						if (baseline.UnitLimit > 0f) gi.m_LiquidItem.m_LiquidCapacity = ItemLiquidVolume.FromLiters(baseline.UnitLimit);
					}
					return;

				case ContentKind.Food:
					if (gi.m_FoodItem != null) gi.m_FoodItem.m_CaloriesRemaining = amount;

					// A food item always carries the weight of one whole unit: the game scales it by the share of
					// the calories that are left. Writing that share in here as well scales it twice, which is how
					// a pie that should have left 0.5 kg of meat left 0.25 kg instead.
					gi.WeightKG = FromKilograms(baseline.UnitWeightKg);
					return;
			}

			gi.WeightKG = FromKilograms(baseline.UnitWeightKg * fraction);
		}

		/// <summary>
		/// Puts the weight of a food item back to the weight of one whole unit.
		/// </summary>
		/// <remarks>
		/// A food item stores the weight of a whole unit and the game scales it by the calories that are left, so a
		/// half eaten piece is shown at half its weight without anything being written. Two mistakes are undone here,
		/// each recognised by its own signature and nothing else touched, so a weight another mod chose stays:
		/// a build before this one wrote the calorie share into the weight as well, which the game then scaled again -
		/// a 0.5 kg piece came out as 0.25 kg - and a unit whose count was repaired against a piece that was almost
		/// gone was written as the fraction of a unit that piece was taken for, while still holding all its calories.
		/// Both numbers are saved with the item, so neither corrects itself.
		/// Measured against the prefab, never against the weight the item carries: that is the value that went wrong.
		/// </remarks>
		private static void RepairFoodWeight(GearItem gi, Baseline baseline)
		{
			FoodItem? food = gi.m_FoodItem;
			if (food == null || food.m_CaloriesTotal <= 0f) return;

			float whole = PrefabWeightOf(gi, baseline.UnitWeightKg);
			if (whole <= 0f) return;

			float current = ToKilograms(gi.WeightKG);
			if (current <= 0f) return;
			if (Nearly(current, whole)) return;

			float ratio = Mathf.Clamp01(food.m_CaloriesRemaining / food.m_CaloriesTotal);

			// Read against the weight the piece was measured with, because that is the number the mistake used
			bool carriesShare = ratio < 1f - Epsilon
				&& baseline.UnitWeightKg > 0f
				&& Nearly(current, baseline.UnitWeightKg * ratio);

			bool weighedAsPart = ratio >= 1f - Epsilon && current < whole * 0.9f;

			if (!carriesShare && !weighedAsPart) return;

			gi.WeightKG = FromKilograms(whole);

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;

			ReportOnce($"food-weight:{name}", carriesShare
				? $"Stack content: {name} carried {current:F3} kg for a piece holding {ratio:P0} of its calories, "
					+ $"which the game weighs again - put back to {whole:F3} kg"
				: $"Stack content: {name} carried {current:F3} kg while still holding every calorie of a whole unit - "
					+ $"put back to {whole:F3} kg");
		}

		/// <summary>
		/// The weight of one whole unit, read from an item that may already be partly used.
		/// </summary>
		/// <remarks>
		/// Food reports what is left of it, scaled by the calories, so a half eaten piece says half a kilo. A
		/// baseline has to describe a whole unit: taken from a piece it would shrink a little more every time one
		/// is split off, and every later split would be weighed against the wrong number.
		/// </remarks>
		private static float UnitWeightOf(GearItem gi, ContentKind kind)
		{
			float single = ToKilograms(gi.GetSingleItemWeightKG(false));

			if (kind != ContentKind.Food) return single;

			FoodItem? food = gi.m_FoodItem;
			if (food == null || food.m_CaloriesTotal <= 0f) return single;

			float ratio = Mathf.Clamp01(food.m_CaloriesRemaining / food.m_CaloriesTotal);

			// A piece this close to empty says nothing about how heavy a whole one is: scaled back up it lands
			// anywhere, and every later repair is measured against that number. Only the prefab is still whole.
			if (ratio < 0.05f) return PrefabWeightOf(gi, single);

			return single / ratio;
		}

		/// <summary>
		/// The weight one whole unit of this prefab is made with, or the given fallback when the prefab says nothing.
		/// </summary>
		/// <remarks>
		/// This is the only weight that cannot have been written over: the weight on a gear item is saved with it,
		/// so a value an earlier build got wrong follows the item forever and any repair measured against it agrees
		/// with itself and changes nothing.
		/// </remarks>
		private static float PrefabWeightOf(GearItem gi, float fallback)
		{
			if (gi.m_GearItemData == null) return fallback;

			float prefab = ToKilograms(gi.m_GearItemData.BaseWeightKG);

			return prefab > 0f ? prefab : fallback;
		}

		/// <summary>
		/// Puts the weight of a powder or a liquid back to the weight of its empty container.
		/// </summary>
		/// <remarks>
		/// Both kinds of item derive their weight from the amount they hold, so any weight of their own is added to it.
		/// The value a stack should carry is the one in its gear data; anything else was written by an earlier build of
		/// this mod and has since been saved, so it would follow the item forever.
		/// </remarks>
		private static void RestoreContainerWeight(GearItem gi, Baseline baseline)
		{
			if (gi.m_GearItemData == null) return;

			float current = ToKilograms(gi.WeightKG);
			if (current <= 0f) return;

			float baseWeight = ToKilograms(gi.m_GearItemData.BaseWeightKG);

			// Only values this mod could have written are touched: a full bag, a part of one, or a whole stack of them
			bool writtenByUs = Nearly(current, baseline.UnitWeightKg)
				|| Nearly(current, baseline.UnitWeightKg * Mathf.Max(1, gi.m_StackableItem?.m_Units ?? 1));

			if (!writtenByUs) return;
			if (Nearly(current, baseWeight)) return;

			gi.WeightKG = gi.m_GearItemData.BaseWeightKG;

			string name = CommonUtilities.NormalizeName(gi.name) ?? gi.name ?? string.Empty;

			ReportOnce($"weight:{name}", $"Stack content: {name} carried {current:F3} kg of its own on top of its amount, "
				+ $"put back to {baseWeight:F3} kg");
		}

		/// <summary>
		/// Reads the recorded amount of one unit, or what the item itself says a full unit is.
		/// </summary>
		/// <remarks>
		/// A food item states its own ceiling in <see cref="FoodItem.m_CaloriesTotal"/>, which needs no baseline, is
		/// exact, and is the only value that survives the item being cooked - so it is read fresh every time and a
		/// recorded value is never trusted for food. Powders and liquids have no such field - their limit is raised
		/// along with the stack - so they are only ever measured against the value recorded when the item was whole.
		/// </remarks>
		private static bool TryGetBaseline(GearItem gi, ContentKind kind, out Baseline? baseline)
		{
			baseline = null;

			if (kind == ContentKind.Food)
			{
				FoodItem? food = gi.m_FoodItem;
				if (food == null || food.m_CaloriesTotal <= 0f) return false;

				// A food baseline is only ever read straight away, so the same instance is filled in again instead of
				// building one per call: the sweep asks this for every food item twice a second.
				s_FoodBaseline.Kind = kind;
				s_FoodBaseline.UnitContent = food.m_CaloriesTotal;
				s_FoodBaseline.UnitWeightKg = UnitWeightOf(gi, kind);
				s_FoodBaseline.UnitLimit = 0f;

				baseline = s_FoodBaseline;

				RegisterFoodName(gi, food, kind);

				return true;
			}

			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;

			if (!string.IsNullOrWhiteSpace(name) && s_Baselines.TryGetValue(name, out Baseline? known))
			{
				baseline = known;
				return baseline.UnitContent > 0f;
			}

			return false;
		}

		/// <summary>
		/// Makes a food prefab known by name, so <see cref="KnowsPrefab"/> answers for it once the item has been seen.
		/// </summary>
		/// <remarks>
		/// The entry is a marker, not a measurement: food is always compared against the calorie total the item reports
		/// at that moment, never against a recorded number. Written once per prefab, which is what keeps the sweep from
		/// allocating a baseline per food item per tick.
		/// </remarks>
		private static void RegisterFoodName(GearItem gi, FoodItem food, ContentKind kind)
		{
			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;
			if (string.IsNullOrWhiteSpace(name)) return;
			if (s_Baselines.ContainsKey(name)) return;

			s_Baselines[name] = new Baseline
			{
				Kind = kind,
				UnitContent = food.m_CaloriesTotal,
				UnitWeightKg = s_FoodBaseline.UnitWeightKg,
				UnitLimit = 0f
			};
		}

		private static Baseline? EnsureBaseline(GearItem gi, StackableItem stack, ContentKind kind, float content)
		{
			string name = CommonUtilities.NormalizeName(gi.name) ?? string.Empty;
			if (string.IsNullOrWhiteSpace(name)) return null;

			if (s_Baselines.TryGetValue(name, out Baseline? known)) return known;

			// No baseline was recorded, which means this prefab was never seen while it was whole. The stack itself
			// is the best remaining description of a single unit: it is only ever built out of whole ones.
			int units = Mathf.Max(1, stack.m_Units);

			Baseline baseline = new()
			{
				Kind = kind,
				UnitContent = content / units,
				UnitWeightKg = UnitWeightOf(gi, kind),
				UnitLimit = kind == ContentKind.Food ? 0f : ReadLimit(gi, kind) / units
			};

			if (baseline.UnitContent <= 0f) return null;

			s_Baselines[name] = baseline;

			DebugLog.Write($"Stack content: no recorded unit for {name}, taking {baseline.UnitContent:F3} from the stack");

			return baseline;
		}

		/// <summary>Puts a stack into the player's inventory, unless the game already put it there</summary>
		/// <remarks>
		/// Also used for a stack this mod took out of another one on purpose - the units a curing box could not take
		/// go back into the bag as their own stack.
		/// </remarks>
		internal static void PlaceInInventory(GearItem part, GearItem source)
		{
			Inventory? inventory = GameManager.GetInventoryComponent();
			if (inventory == null) return;

			if (Holds(inventory, part)) return;

			part.m_InPlayerInventory = true;
			part.m_BeenInPlayerInventory = true;

			inventory.AddGear(part, false);

			if (!Holds(inventory, part))
			{
				Main.Logger.Log($"Stack split: the inventory did not take the leftover of {source.name}", FlaggedLoggingLevel.Always);
			}
		}

		/// <summary>
		/// The container this stack currently sits in, or null when it is in the bag or on the ground.
		/// </summary>
		/// <remarks>
		/// <c>m_LastContainer</c> is the game's own back reference, but it is a "last seen" field: it keeps pointing at
		/// a container after the item has been taken out of it, and the item may be in the bag by then. The container's
		/// own list is what decides, so the reference is only used to find the candidate.
		/// </remarks>
		private static Container? HomeContainer(GearItem gi)
		{
			try
			{
				Container? container = gi.m_LastContainer;
				if (container == null) return null;
				if (container.m_Items == null) return null;

				int id = gi.m_InstanceID;
				int count = container.m_Items.Count;

				for (int i = 0; i < count; i++)
				{
					GearItemObject? entry = container.m_Items[i];
					if (entry == null) continue;

					GearItem? item = entry.m_GearItem;
					if (item == null) continue;
					if (item.m_InstanceID == id) return container;
				}
			}
			catch
			{
			}

			return null;
		}

		/// <summary>Puts a split-off part into the container the stack it came from lives in</summary>
		/// <remarks>
		/// <c>Container.AddGear</c> validates nothing, not the kind and not the capacity, so the room is checked here:
		/// a repair must never push a container past what it can hold.
		/// </remarks>
		private static void PlaceInContainer(GearItem part, Container container)
		{
			if (part == null || container == null) return;

			if (!HasRoom(container, part))
			{
				Main.Logger.Log($"Stack split: {container.name} is full, the leftover of {part.name} waits", FlaggedLoggingLevel.Always);
				UnityEngine.Object.Destroy(part.gameObject);

				return;
			}

			part.m_InPlayerInventory = false;
			part.m_IsInSatchel = false;

			try
			{
				container.AddGear(part);
			}
			catch (Exception e)
			{
				Main.Logger.Log($"Stack split: the container did not take the leftover of {part.name}: {e.Message}", FlaggedLoggingLevel.Always);
			}
		}

		/// <summary>True when the container still has room for one more part</summary>
		private static bool HasRoom(Container container, GearItem part)
		{
			try
			{
				float capacity = ToKilograms(container.m_Capacity);
				if (capacity <= 0f) return true;

				float used = ToKilograms(container.GetTotalWeightKG());
				float needed = ToKilograms(part.GetItemWeightKG(false));

				return used + needed <= capacity + 0.001f;
			}
			catch
			{
				return true;
			}
		}

		internal static bool Holds(Inventory inventory, GearItem gi)
		{
			Il2CppSystem.Collections.Generic.List<GearItemObject>? items = inventory.m_Items;
			if (items == null) return false;

			int id = gi.m_InstanceID;
			int count = items.Count;

			for (int i = 0; i < count; i++)
			{
				GearItemObject? entry = items[i];
				if (entry == null) continue;

				GearItem? item = entry.m_GearItem;
				if (item == null) continue;
				if (item.m_InstanceID == id) return true;
			}

			return false;
		}

		/// <summary>Looks at the items that have left the inventory since the last tick</summary>
		/// <remarks>
		/// A dropped item is out of the inventory and out of reach of the sweep, but it is the one that most often
		/// carries the amount of the stack it was split from. Each entry is handled once - the item stays in the world
		/// and must not be touched again from here, because it is no longer ours to maintain.
		/// </remarks>
		private static void CheckWatched()
		{
			if (s_Watch.Count == 0) return;

			for (int i = 0; i < s_Watch.Count; i++)
			{
				GearItem? gi = s_Watch[i];
				if (gi == null) continue;

				try
				{
					Clamp(gi, "left the inventory");
				}
				catch (Exception e)
				{
					DebugLog.Write($"Dropped item check failed: {e.Message}");
				}
			}

			s_Watch.Clear();
		}

		/// <summary>Drops trackers whose gear item no longer exists, so the table does not grow all session</summary>
		/// <remarks>
		/// The sweep relies on a destroyed Unity object comparing equal to null, which does not have to hold through
		/// interop. The ceiling makes the table bounded either way: emptying it only costs one repair pass, because a
		/// stack without a track is simply registered again the next time it is looked at.
		/// </remarks>
		private static void PruneTracks()
		{
			if (s_Tracks.Count > TrackLimit)
			{
				ReportOnce("track table", $"Stack tracking table reached {s_Tracks.Count} entries, starting over");

				s_Tracks.Clear();

				return;
			}

			if (s_Tracks.Count < 256) return;

			List<int>? dead = null;

			foreach (KeyValuePair<int, Track> pair in s_Tracks)
			{
				if (pair.Value.Gear != null) continue;

				(dead ??= new List<int>()).Add(pair.Key);
			}

			if (dead == null) return;

			foreach (int id in dead) s_Tracks.Remove(id);
		}

		private static void ReportOnce(string key, string message)
		{
			if (!s_Reported.Add(key)) return;

			DebugLog.Write(message);
		}

		private static string Describe(float before, float after, ContentKind kind)
		{
			return kind == ContentKind.Powder
				? $"content {before:F3} -> {after:F3} kg"
				: $"volume {before:F2} -> {after:F2} L";
		}

		private static string DescribePartial(float fraction, Baseline baseline, ContentKind kind)
		{
			float amount = baseline.UnitContent * fraction;

			return kind switch
			{
				ContentKind.Powder => $"{amount:F3} kg",
				ContentKind.Liquid => $"{amount:F2} L",
				_ => $"{amount:F0} cal"
			};
		}

		/// <summary>
		/// The numbers the game itself works with, printed next to every repair.
		/// </summary>
		/// <remarks>
		/// A wrong weight on screen can come from the amount, from the item's own weight, or from the way the game
		/// multiplies the two, and the three look identical from the outside. Printing all of them together means one
		/// log line is enough to tell which one moved.
		/// </remarks>
		private static string Audit(GearItem gi, ContentKind kind)
		{
			string amount;

			switch (kind)
			{
				case ContentKind.Powder:
					amount = $"powder={ToKilograms(gi.m_PowderItem == null ? ItemWeight.Zero : gi.m_PowderItem.m_Weight):F3}kg";
					break;

				case ContentKind.Liquid:
					amount = $"liquid={ToLiters(gi.m_LiquidItem == null ? ItemLiquidVolume.Zero : gi.m_LiquidItem.m_Liquid):F2}L";
					break;

				default:
					amount = $"cal={gi.m_FoodItem?.m_CaloriesRemaining ?? 0f:F0}/{gi.m_FoodItem?.m_CaloriesTotal ?? 0f:F0}";
					break;
			}

			float own = ToKilograms(gi.WeightKG);
			float reported = ToKilograms(gi.GetItemWeightKG(false));
			float single = ToKilograms(gi.GetSingleItemWeightKG(false));

			return $"units={gi.m_StackableItem?.m_Units ?? 1} {amount} own={own:F3} item={reported:F3} single={single:F3}";
		}

		private static bool Nearly(float a, float b)
		{
			if (float.IsNaN(a) || float.IsNaN(b)) return false;

			float scale = Mathf.Max(1f, Mathf.Max(Mathf.Abs(a), Mathf.Abs(b)));

			return Mathf.Abs(a - b) <= Epsilon * scale;
		}
	}
}
