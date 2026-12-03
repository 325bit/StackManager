# 1.5 kg that was never split into 1.0 kg and 0.5 kg

## Symptom

Butchering a single rabbit produced 1.5 kg of meat. The item showed as a stack of **two** portions of 0.75 kg
(`×2`, `1.50 公斤`) instead of one 1.0 kg piece plus one 0.5 kg piece, and clicking it turned it into a single
1.00 kg item.

The second half of that is the repair finally running: the detail panel shows the 1.0 kg keeper, and the 0.5 kg
piece was split off at the same moment. So the item was repairable all along - it just was not being repaired
until the click moved it.

## Root cause

The repair opens with a guard written for the wrong shape.

```csharp
// StackContentSync.cs, Normalize, up to 1.4.0
// A stack of one is allowed to be a part: that is exactly what the game itself hands out after a bite
if (stack.m_Units < 2) return true;
```

"A stack of one may be a part" is true for a piece that has been **eaten down** - 0.6 kg of a 1.0 kg unit is a
legitimate single unit and must not be touched. It is not true for a piece that is **heavier than a unit**. A
carcass hands out its yield as one item: `CarcassYieldTweaker.json` gives rabbit meat `0.98`-`1.95` kg, so a
1.5 kg portion is one item holding 750 calories against a 500 calorie unit. The guard returns before the amount
is ever divided into whole units, so 1.5 kg stays 1.5 kg forever - no split line, no repair, nothing.

The same guard, in the same shape, also stands in front of `SettleStack` (the pass that runs right after a merge),
so a piece that a merge put into that state is skipped there too.

A second hole sat in front of it. `Clamp` runs before `Normalize` in every reconcile, and it cuts anything holding
more than one unit's worth back to exactly one unit's worth. Food stores the amount of **one** unit, so a copied
stack inherits that amount and never the total of the stack it came from - which means the shape `Clamp` was
written for cannot occur in food, while the shape it does hit is a real portion. Left as it was, the 1.5 kg piece
would have been cut to 1.0 kg and the missing 0.5 kg would have been gone from the save.

## Evidence

- Screenshot 1: one cell with `×2` and `1.50 公斤`. The grid weight is `GetSingleItemWeightKG × m_Units`, and for
  food the single weight is the nominal one scaled by the calorie share, so `1.50 / 2 = 0.75 kg` per unit means
  **375 cal per unit** against a 500 cal unit.
- Screenshot 2, after the click: a single item at `1.00 公斤`, no count badge - one unit at 500 cal. 375 + 125
  does not add up to anything, but `2 × 375 = 750 = 500 + 250` does: the repair turned the stack into one full unit
  and one 0.5 kg piece, exactly as `Normalize` is supposed to.
- `Latest.log`, the two harvests of that session:

  ```
  15:42:35.464  AddStack FOOD: GEAR_RawMeatRabbit (cal=500/500 units=1)
  15:42:36.715  Stack content: GEAR_RawMeatRabbit held 0.92 units spread over 2, collapsed to one (idle check)
                [units=1 cal=460/500 own=1.000 item=0.920 single=0.920]
  15:43:05.908  AddStack FOOD: GEAR_RawMeatRabbit (cal=500/500 units=1)
  15:43:07.192  Stack content: GEAR_RawMeatRabbit now holds 1 whole units instead of 1.00 (idle check)
  ```

  Both portions were **created at 500 cal and one unit** - the yield is written after `AddStack`, which is why the
  log shows a full unit - and in both cases the idle check found a count of two. The second one held 250 cal per
  unit (total 500 cal, i.e. 1.0 kg) and was recounted to one unit. So a merge is what raises the count on a fresh
  portion, and the yield then lands on the merged item.
- No `Stack split` line exists for either portion. There are eight in the log, all from the previous session
  (15:40:56 - 15:41:09), none after 15:42. The 1.5 kg piece was therefore never passed to the split - which is
  what the `m_Units < 2` guard does.
- No `Stack content: ... cut back to ...` line and no `carried ... put back to ...` line either, so `Clamp` never
  ran on it. The item was outside the sweep that would have reached `Normalize`: `IdleCheck` walks
  `Inventory.m_Items` only, and `Container_AddGear` / `SyncContainer` are the only container entry points. It was
  repaired the moment the click moved it into the bag.
- Save `sandbox3` (2026-12-03 15:13, before that session) holds 121 separate rabbit meats in the Quonset drawer,
  one of them `m_UnitsProxy: 234` at 500 cal. The drawer was never swept and never repaired, which is the same
  blind spot seen from the other side.

## Fix

1. `Normalize` divides the amount first and only then decides whether the stack may be left alone:

   ```csharp
   int unitsBefore = stack.m_Units;
   float totalUnits = TotalUnits(kind, unitsBefore, content, baseline.UnitContent);

   if (unitsBefore < 2 && (kind != ContentKind.Food || totalUnits <= 1f + SnapFraction)) return true;
   ```

   A single unit at or below one unit's worth is still left exactly as it is; a single unit above it now goes
   through the ordinary split and becomes whole units plus a leftover. Only food is judged this way: a powder or a
   liquid states the total of the stack, so one bag holding several kilos stays the business of `Clamp` and
   `RebuildFromAmount`.
2. `Clamp` no longer cuts food back while it claims a single unit. Food cannot hold the total of a stack in the
   first place, so the shape is a portion and not a copy, and cutting it deletes calories.
3. `SettleStack` uses `HoldsMoreThanOneUnit` instead of the bare count, so a piece a merge left heavier than a unit
   is still repaired there.

## Diagnostics added

`ReportOverfull` writes one line per shape, from the top of `ReconcileStack` before anything repairs it:

```
Stack content: GEAR_RawMeatRabbit holds 1.50 units' worth in 2 unit(s), in the bag
  [units=2 cal=375/500 own=1.000 item=1.500 single=0.750]
```

The numbers are the point: `cal` against `item` and `single` is what separates "a merge raised the count of a part"
from "a yield was divided across the count it landed on". The line is reported once per item name and count.

## Open question

Which writer raised the count is **not** proven. The two candidates both fit the arithmetic above:

- a vanilla merge that took a fresh 500 cal portion into an existing full stack, after which the yield was written
  as `750 / units = 375`;
- a merge that averaged the condition of a full and a half piece (500 and 250), which lands on the same 375.

`CaptureMerge` / `ApplyMerge` and the `FoodStackingRules` guards are all in the path of the first candidate and
none of them logged a refusal, which points at a merge that ran before the yield was written rather than at a
guard failure. The new `ReportOverfull` line is what will settle it on the next report, together with whether the
item was in the bag or in a container at that moment.

## What this does not change

- A single piece at or below one unit's worth is still never split: that is what the game hands out after a bite.
- A part is still never a merge target and still never joins a stack.
- Powder and liquid are untouched: they state the total of the stack, so `Clamp` still cuts them back.

## Checking a future build

Butcher one rabbit and read the backpack: the portion must appear as one whole unit plus a piece, never as a stack
of two. The log holds one `Stack split: GEAR_RawMeatRabbit held 1.50 units worth, now 1 full units plus one 250 cal
piece` line, and no `holds ... units' worth in 2 unit(s)` line. If the latter appears, the count was raised again
and the line names where the item was sitting.
