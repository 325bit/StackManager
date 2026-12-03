# A pile of whole units that never became one stack

## Symptom

Butchering a batch of small game left the backpack full of single portions instead of one pile. Eight rabbits
should have produced a stack of eight one-kilo pieces plus whatever pieces were short of a kilo; what came out
was a handful of one- and two-unit stacks, and no stack of eight anywhere.

A drawer in the same session held the worse version of it: `GEAR_RawMeatRabbit` as **8 units at 194.1 calories
each**, which is eight pieces of 0.39 kg - 3.1 kg for what should have been eight kilos.

## Root cause

Two separate gaps. The first is why the pile never forms, the second is why a damaged pile never gets repaired.

### 1. Nothing joins two stacks that both hold whole units

The rule this mod implements is "only a whole unit joins a stack". `Normalize` enforces it by rebuilding a stack
from the amount it holds: whole units stay, the leftover becomes its own piece. The opposite direction - joining
two stacks that are already whole - was never implemented, and the game does not do it either: it merges only
when an item is *added* to the inventory, and only into an existing stack. Two stacks that already sit in the bag
are never combined.

That is normally invisible, because the item being added is the one that does the joining. A harvested portion is
the exception. It carries its own weight in its calories - 1.39 kg of rabbit meat is one unit holding 695 cal -
so it matches no existing stack, `CanStackItems` refuses every candidate, and it lands as a stack of its own. The
repair then splits it into one whole unit plus a 0.39 kg piece:

```
15:13:46.446  Stack split: GEAR_RawMeatRabbit held 1.39 units worth, now 1 full units plus one 194 cal piece
15:13:47.469  Stack split: GEAR_RawMeatRabbit held 1.85 units worth, now 1 full units plus one 427 cal piece
15:13:48.477  Stack split: GEAR_RawMeatRabbit held 1.63 units worth, now 1 full units plus one 315 cal piece
15:13:49.490  Stack split: GEAR_RawMeatRabbit held 2.03 units worth, now 2 full units plus one  16 cal piece
15:13:57.114  Stack split: GEAR_RawMeatRabbit held 1.84 units worth, now 1 full units plus one 420 cal piece
15:13:59.142  Stack split: GEAR_RawMeatRabbit held 2.80 units worth, now 2 full units plus one 402 cal piece
```

Six splits, and not one of them leaves a stack above two units. The whole units exist and are correct; they are
simply spread over six stacks. Nothing in the mod ever joins them.

Bear meat in the same save (`GEAR_RawMeatBear`, 67 units) only looks right because a single bear harvest yields
ninety units in one item, so one harvest alone builds the big stack.

### 2. A stack in a container was never repaired

`Normalize` refuses to split anything that is not in the player's inventory or satchel:

```csharp
if (!gi.m_InPlayerInventory && !gi.m_IsInSatchel)   // StackContentSync.cs, before 1.4.0
{
    ReportOnce($"away:{name}", $"Stack split: {name} holds {totalUnits:F2} units but is not in the player "
        + "inventory, the split waits until it is");

    return false;
}
```

The comment assumed the item would be picked up later. A stack in a container never is, and nothing sweeps
containers, so a damaged stack stays damaged for the rest of the save. That is why the eight-unit stack survived
in the drawer: `ReportOnce` never fired either, because the instance was not tracked and `ReconcileStack` records
an untracked stack and returns before reaching the split.

## Evidence

- Save `sandbox3` (2026-12-03 15:13:14, taken before the batch): the player's inventory holds **no** rabbit or
  ptarmigan meat at all, so every portion seen during the batch was produced by it.
- `CarcassYieldTweaker.json`: rabbit meat is `0.98`-`1.95` kg per carcass, ptarmigan `1.0`-`2.0` kg, and a
  ptarmigan carries 8 hides. The batch line `hide 56` is therefore 7 birds, and `meat 21.7 kg` over 14 carcasses
  is 1.55 kg each - inside those ranges, which proves one harvest action took the whole carcass.
- Log, `15:13:33.988`: `Batch start: 14 carcass(es), mode=All, tool=..., planned=6 min, meat 21.7 kg, hide 56`.
  `15:13:57.853`: `Small game butchered: 14 carcass(es).` No skips, no warnings - the harvest side is clean.
- Log, `15:14:18.317` and `15:14:24.655`: the same stack reads `calories 194.1/500.0` at `units 1` and then at
  `units 8`. Calories byte-identical while the count moved means the writer only touched `m_Units`; a vanilla
  merge averages the calories of the two sides, so it cannot produce this.
- Log, `15:14:18.662` and `15:14:21.717`: `Container_Sorter` reports `放入 8 件 ... 其中 6 件并进已有堆叠` and
  `放入 5 件 ... 4 件并进已有堆叠` between those two reads. `ContainerTransfer.MergeInto` merges with
  `target.m_StackableItem.m_Units = targetUnits + units;` and its `FindMergeTarget` matched on name and freshness
  only. That path is fixed in Container Sorter 1.12.0.
- Its weight check caught the small sources (`应该 +0.06kg，实际 +1kg`, `应该 +0.39kg，实际 +1kg`, both rolled
  back) and could not catch a one-kilo source: adding one unit always moves the total by about one unit's weight,
  whatever the target holds.

## Fix

1. `StackContentSync.ConsolidateWholeUnits` runs at the end of every idle sweep. It groups the stacks of each
   prefab, keeps the first, and adds the units of every later stack that holds whole units into it. Whole units of
   one prefab are identical - same weight, same calories - so the merge moves a count and nothing else. A part is
   never a target (`IsPartialUnit`), gear the game stacks on its own is skipped (`ContentKind.None`), and freshness
   still has to be inside the limit the stack itself allows.
2. The emptied stacks are removed and destroyed after the walk, never during it, so the inventory list is not
   mutated while it is being read. A stack that cannot be taken out of the bag gives its units back
   (`TakeBack`) instead of leaving the same units counted twice.
3. `Normalize` now places the leftover in the container the stack lives in. `HomeContainer` checks the container's
   own list rather than trusting `m_LastContainer`, which is a "last seen" field and keeps pointing at a container
   after the item has left it. `PlaceInContainer` checks the remaining capacity first, because
   `Container.AddGear` validates nothing.

## What this does not change

- A part still stays on its own, and it is still never a merge target.
- Powder and liquid consolidation goes through the same unit-count setter as every other merge, so
  `ApplyUnitsChange` scales their content to the new count. Food stores one unit's worth, so nothing is scaled.
- Arrows, matches, bones and every other item without a food, powder or liquid component are untouched: they are
  not part of the whole-portion family and keep whatever rules the game gave them.

## Checking a future build

Butcher eight rabbits in one batch and open the backpack: the whole units must end up in **one** stack, and the
partial pieces must each stay single. The log holds one `Consolidate: <prefab> took N whole unit(s), now holds M`
line per joined stack, and no `Stack split` line that leaves the stack below one unit. Then put that pile in a
container, break one piece down so the stack no longer matches its count, and confirm the container repairs it
with a `Stack split: ... now N full units plus one ... piece (container merge)` line.
