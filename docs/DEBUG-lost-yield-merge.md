# A harvested portion's yield that went into a leftover and disappeared

## Symptom

Butchering rabbits one at a time left far less meat than the carcasses were worth. Twelve pelts in the bag (one per
rabbit) and a couple of kilos of meat in total, with pieces like `0.33`, `0.08`, `0.87` and `1.00` kg where every
rabbit should have produced 0.98-1.95 kg. Nothing was ever reported as destroyed: no failed split, no full container,
no refused merge.

## Root cause

`FoodStackingRules.RefusesToTakeUnits` opened with:

```csharp
StackableItem? stack = gi.m_StackableItem;

// A component this mod did not create follows whatever rules its owner set up
if (stack == null) return false;          // FoodStackingRules.cs, up to 1.4.1
if (!IsOwnStack(gi)) return false;

if (!IsPartialUnit(gi)) return false;
```

The intent was "an item without a component of ours is none of our business". But the mod itself removes that
component from every part on purpose:

```csharp
// GearItem_Deserialize.cs, StripFromPartialUnit
if (FoodStackingRules.IsFullUnit(gi)) return;
DropComponent(gi, stack);
DebugLog.Write($"Unstackable {gi.name}: it is no longer a complete unit");
```

So the one item that must never accept units - a 0.33 kg leftover - is exactly the item that carries no component,
and the guard waved it through. The game then matched it by prefab, raised its count and left the calories alone.
Every merge in this mod's own comments says the same thing: *"a vanilla merge only adds to `StackableItem.m_Units`;
nothing moves the amount across."*

The window that makes it bite is the harvest itself. A portion is instantiated at 500 cal (one full unit), the mod
gives it a `StackableItem`, and the harvest writes the yield a few milliseconds later. In between, the portion looks
like a complete unit, so `KeepsOutOfStack` lets it travel - into a leftover, which wins the calories because it is the
stack that already existed.

`KeepsOutOfStack` had already been fixed for exactly this reason (an item with no component is still judged); the
other direction was missed.

## Evidence

Log, 1.4.1 session, three harvests in a row:

```
16:21:12.966  AddStack FOOD: GEAR_RawMeatRabbit (cal=500/500 units=1)
16:21:14.357  Stack content: GEAR_RawMeatRabbit held 0.04 units spread over 2, collapsed to one
              [units=1 cal=19/500 own=1.000 item=0.040 single=0.040]
16:21:16.407  Stack content: GEAR_RawMeatRabbit held 0.66 units spread over 2, collapsed to one
              [units=1 cal=332/500 own=0.995 item=0.660 single=0.660]
```

Read the second one backwards. `Audit` is printed after the repair, so `cal=332` on one unit is the state that was
kept. `TotalUnits` said 0.66, which for food is `share x units` = `0.332 x 2`, so the stack held **166 cal per unit
across two units** - 332 cal in total, 0.66 kg. The piece that had just been harvested was 500 cal (1.0 kg) and was
allowed to join it. 166 + 500 = 666 cal went in, 332 cal came out: **334 cal, one third of a kilo, was gone.**

The 19 cal line is the same shape from the other end - two units holding 9.5 cal each after a fresh portion joined.

Neither guard logged anything in the whole session except one `FoodStack: ... (calories 331.5/500.0, units 1) is
partial, keeping it out of the stack`, which is the *incoming* direction. `RefusesToTakeUnits` never logged once,
because it never got past `if (stack == null) return false;`.

Conservation checks on the split side are clean - every `Stack split` line in the session adds up, e.g.
`held 2.71 units worth, now 2 full units plus one 355 cal piece` (1355 = 1000 + 355). The loss was never in the
split.

The bag is at its worst right after a reload. `StripFromPartialUnit` runs while the save is applied, so every leftover
in it loses its component at once - `16:22:27` in the same log holds five `AddStack` / `Unstackable` pairs in six
milliseconds - and from that moment every leftover is an open merge target for anything harvested.

## Fix

`RefusesToTakeUnits` now judges the content first and the ownership second, mirroring `KeepsOutOfStack`:

```csharp
// An item carrying no component is still judged: a part is stripped of its component on purpose
if (stack != null && !IsOwnStack(gi)) return false;

if (!IsPartialUnit(gi)) return false;
```

A part is now refused as a merge target whether or not it still carries a component, so the harvested portion is
added as its own stack instead - and the sweep then splits it into whole units plus a leftover, which is where the
yield is supposed to go.

## Checking a future build

Butcher rabbits one at a time and watch the log for `FoodStack: GEAR_RawMeatRabbit (...) is partial, keeping other
units out of it`. Those lines are the refusal firing; before 1.4.2 there was at most one per session. Then add up the
meat in the bag against the carcasses butchered - the total must be inside `0.98`-`1.95` kg per rabbit, and no
`collapsed to one` line may show a stack whose two units hold less than the portion that was just harvested.

The `Stack content: ... holds N.NN units' worth in M unit(s)` line added in 1.4.1 is the other half of the check: it
names any portion that is still heavier than one unit, and where it was sitting when the sweep found it.

## Correction added later: the bigger hole was the merge window itself

The fix above was necessary and is not sufficient. The next session on 1.4.2 (log from `16:31:11`) lost two more
piles, and this time the leftovers involved all carried a component - `FoodStack:` never logged once, so no guard
fired and nothing looked wrong to any content-based rule.

Two harvests, read from the screenshots and the log together:

| harvest | log | bag before | bag after |
|---|---|---|---|
| `16:34:05` | `held 2.78 units worth, now 2 full units plus one 391 cal piece` | one `1.00` | `x2 2.00` + `0.78` |
| `16:35:23` | `held 1.84 units worth, now 1 full units plus one 420 cal piece` | `x2 2.00` | `1.00` + `0.84`, the `x2` gone |

The `1.00` that was in the bag at 16:34 is inside the `x2` afterwards, and the `x2` that was in the bag at 16:35 is
gone. In both cases the item the split acted on held **exactly the new yield** (2.78 units, then 1.84 units) - not the
yield plus what the pile already had (1.00 + 2.78 = 3.78, and 2.00 + 1.84 = 3.84). So the pile's own calories were
replaced by the yield, twice: 0.5 kg and 1.0 kg, which is the "meat the mod ate".

### Mechanism

1. A carcass harvest instantiates its portion from the prefab, which starts as **one complete unit at 500 cal**, and
   `DisableDecay` gives it a `StackableItem` right there (`AddStack FOOD: GEAR_RawMeatRabbit (cal=500/500 units=1)`).
2. The portion is handed to the bag. Vanilla merges it into the existing rabbit-meat stack - legitimately, because at
   that instant both sides are complete units with the same calories. The count goes 1 -> 2.
3. The harvest then writes the yield. It writes it as the **total of the item it created**, spread over the count
   that item has by now, so a 1.39 kg yield on a two-unit stack lands as 695 cal per unit - and the 500 cal the stack
   already held is gone.
4. The next sweep sees a stack whose total is 1.39 kg, splits it into two full units plus a 0.39 kg piece, and reports
   exactly that. Every number is self-consistent; the meat was lost in step 3, before the mod ever looked.

The mod cannot catch this with content: at the moment of the merge the portion is a perfect full unit. What it can
catch is **time** - the portion is brand new, and nothing that new should be allowed to merge.

### Fix (1.4.3)

`StackContentSync.MarkFresh` records every item the moment it is given a component, and `IsFresh` answers for one
second afterwards. `KeepsOutOfStack` and `RefusesToTakeUnits` both refuse a fresh item, so it lands as its own stack,
takes its yield, and is split by the next sweep. `IsConsolidatable` refuses it too, so the consolidation pass cannot
empty it into a pile during that second either. One second later the whole units are joined into the pile by the
consolidation pass, which only ever moves a count between identical whole units and cannot lose content.

### Checking this one

After a harvest the log should show, in this order: `AddStack FOOD: ...`, then a `FoodStack: ... was just created,
keeping it out of the stack` line, then a `Stack split: ... held N.NN units worth, now ...` line, and never a split
whose `held` value is smaller than the sum of the pile it joined plus the new portion. Adding up the meat in the bag
against the carcasses butchered is the same check from the other end.

## Correction added later: the window was measured against the wrong thing (1.4.4)

The 1.4.3 fix above treats "fresh" as "the amount has not arrived yet" and expires it after one second. A butchery
log from the next session shows that assumption is wrong for the consolidation pass:

```
16:46:08.835  AddStack FOOD: GEAR_RawMeatRabbit (cal=500/500 units=1)
16:46:09.675  FoodStack: GEAR_RawMeatRabbit (calories 500.0/500.0, units 1) was just created, keeping other units out of it
16:46:09.937  Consolidate: GEAR_RawMeatRabbit took 1 whole unit(s), now holds 2
```

The portion still held the prefab's own value 840 ms after it appeared, and at 1.1 s the tidy-up pass moved its single
unit into a pile and destroyed it. Nothing was written into that object afterwards, and the carcass contributed
exactly one kilo. The same session split the other carcass correctly two milliseconds after creating it, so the
transfer is not simply slow: the consolidation pass ran inside a window the mod itself had declared closed.

Two conclusions, both applied in 1.4.4:

- The window for the tidy-up has to be about the **item**, not the amount. A carcass, a craft, a transfer and this
  class's own split all hand over an item whose count already looks final, and none of them announce when they are
  done with it. Ten seconds is used instead of one, and the item is excluded from the pass entirely - neither donor
  nor keeper - so consolidation can never be what decides the fate of something just received.
- The freshness table used to delete a timestamp as soon as the short window expired, which would have made any longer
  window impossible to observe. It is now read-only on both paths and pruned in one place.

Still open: the log cannot say whether the carcass held 1.5 kg and the transfer dropped the remainder, or whether it
held 1.0 kg. What it does show is that no `Stack split` and no `Stack split: ... is full` line followed the
`AddStack` for that carcass, so the mod neither received nor discarded a leftover for it.

## Correction added later: the component should never have been on a part (1.4.5)

The four rounds above all add **time**: keep the new portion out of merges for a second, then for ten. That treated a
symptom. The item was carrying something it should never have had.

`DisableDecay.AddStackableToFoodLike` runs in `GearItem.Awake` and decides whether to attach a `StackableItem` by
asking `FoodStackingRules.IsFullUnit`. At that instant **every** food item holds the prefab's own value - the harvest
writes the real yield a few milliseconds later - so the test passes for the carcass remainder as well. The piece this
class splits off carries a copy of the component too, because `InstantiateStackable` clones the whole gear item. So a
part ends up with a component that only complete units are supposed to have, and a component is exactly what the merge
paths look for:

- as a **source** it is poured into a pile as one whole unit, because a merge moves `m_Units` and nothing else. A
  0.63 kg piece hands over a kilo. The container ledger reads `0.46 kg` before and `2.46 kg` after two items it
  reported as `1.63 kg`, and no rollback fires, because a food part reports the weight of a whole unit;
- as a **target** it takes whole units in and spreads the amount it is missing over every unit that joins;
- as a **consolidation candidate** it is emptied into a pile and destroyed.

The load path has always known this: `GearItem_Deserialize.StripFromPartialUnit` removes the component from any
single unit that is not complete, with the note that leaving it attached changes how the crafting system consumes the
item. It simply never ran for an item created during play.

1.4.5 runs the same strip once an item has settled, and immediately on the piece a split produces. A part is then an
ordinary vanilla item and every one of the three paths above stops being reachable - not because a rule remembers to
refuse it, but because the component they look for is gone. The time windows stay as a second line of defence for the
few milliseconds before the amount arrives.

### What the 17:09 run shows

With `Container Sorter 1.12.1` and the 1.4.4 grace in place (the build reports `v1.4.3`, see the ChangeLog note):

```
17:12:06.426  AddStack FOOD: GEAR_RawMeatRabbit (cal=500/500 units=1)
17:12:06.428  Stack split: held 1.63 units worth, now 1 full units plus one 315 cal piece
17:12:20.344  [CONTAINER_LargeKitchenCabinetA (1)] 容量 60kg，已用 0.46kg，剩余 59.54kg
17:12:20.356  整理完成：放入 2 件（1.63kg），容器剩余 57.91kg
17:12:21.975  FoodStack: GEAR_RawMeatRabbit (calories 314.6/500.0, units 1) is partial, keeping it out of the stack
```

The container's used weight moved `0.46 -> 2.09`, which is exactly the `1.63 kg` the two items carried - the phantom
kilo is gone - nothing merged, and the 0.63 kg piece is still its own item afterwards. That closes the sorter half.
