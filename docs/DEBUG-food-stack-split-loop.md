# Food stack split loop - a stack that never stops splitting

## Symptom

Opening the inventory flooded `Latest.log` with `Stack split` lines for a single food item, repeating every
11-15 ms with byte-identical numbers:

```
[01:27:01.008] Stack split: GEAR_CookedPieVenison held 2.41 units worth,
               now 2 full units plus one 133 cal piece (idle check)
```

The inventory grew one real item per pass. A save opened for five minutes held 1756 copies of one cooked pie,
all at the same position, with calories `325 / 260 / 208 / 166.4 / ... / 43.6` - each value 1.25 times smaller
than the one before it.

## Root cause

`StackContentSync.Normalize` counted the units of a food stack as `(units - 1) + content / baseline`.

That formula describes a stack whose first `units - 1` pieces are whole and whose last piece is the leftover.
Food does not work that way: `FoodItem.m_CaloriesRemaining` is the amount of **one** unit, and the game
multiplies it by the count itself. A stack of two pieces holding 325 cal each is 650 cal, or 1.6 units, but the
formula read it as `1 + 0.8 = 1.8` and split off the missing 0.2 as real food.

The extra piece is a full unit (406.25 cal), so it merged with the next full stack immediately, which brought the
same stack back to `units = 2, content = 325` - the exact state it started in. Nothing converged and every pass
added one item.

Trigger: `units >= 2` and `content < one full unit`. Only the cooked pie reached it, because it is the one food
whose calorie ceiling moves after it is made (raw value at spawn, cooked value a moment later), so a bite out of
a stack of two puts the stack into the state above.

## Evidence

The save itself states the semantics. `m_CaloriesRemaining == m_CaloriesTotal` on every full stack, including
`GEAR_CookedBarPemmican` at 327 units with 450 cal and `GEAR_RawMeatWolf` at 32 units with 800 cal - one bar,
one kilogram of meat. Of 1789 food entries in the affected save, **zero** matched the "total of the whole stack"
reading (`remaining == units * total`).

Three places in the same file already used the per-unit reading and disagreed with `Normalize`: `IsInStep`,
`Clamp`, and `SetWholeUnits`.

Arithmetic check over those 1789 entries: the old formula leaves 531 of 531 stacks that reach the split branch
with a different total than they started with (650 -> 731.25 cal, +81.25). The corrected formula leaves 0 of 531.

## Fix

- `TotalUnits()` keeps the count for food. A stack that really does state the total of all its units is still
  recognised, by that total matching the count exactly - a single unit cannot hold more than one.
- The split is now read back before the part is handed over: `expected = totalUnits * unitContent` against
  `kept * units + partContent` (food) or `kept + partContent` (powder, liquid). A mismatch destroys the part,
  restores the stack and logs one `ERROR` line instead of writing a wrong amount to the save.

## What this does not change

Powder and liquid state the total of the stack, so their branch of `TotalUnits` returns the same value as before.
`MergeInto` still returns early for food, which is correct under the per-unit reading: merging two units cannot
change what one unit holds.

## Checking a future build

The one number that must hold is the total: split a stack and the calories before and after have to be equal.
A stack of two half eaten pies (325 each) has to become one full pie plus a 0.6 piece, never one full plus 0.8.
