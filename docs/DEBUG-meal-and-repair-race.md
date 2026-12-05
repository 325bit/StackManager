# Meal and repair race - a stack eaten during a crafting session

## Symptom

A stack of 12 stalker's pies (`GEAR_CookedPiePredator`) was being eaten. As soon as the first person eating
animation appeared, the crafting panel was opened and an item was made. Two things happened at once:

- the weight of the whole pile fell with every bite, as if all 12 pies were being eaten together;
- the pile lost far more than one pie per bite.

Eating the same stack without crafting or sleeping in the middle behaved normally.

## Root cause

Three separate mechanisms line up, and the bug needs all three.

1. **The meal is paid progressively out of one shared number.** Eating is not settled at the end: the eating
   animation's ledger records `m_CaloriesRemaining` when the meal starts and lowers it every frame
   (`ConsumptionLedger.Tick`: `foodItem.m_CaloriesRemaining = Mathf.Max(0f, ... - deltaCalories)`). For food that
   field states **one unit's** worth, so during a ten second meal the stack describes a partly eaten unit - by
   design, and against a stack the game itself never lets you eat.

2. **Vanilla never sees that state, because it splits the bitten unit out.** `HandleEatingCompleteStackableFoodItem`
   instantiates the leftovers of the unit being eaten, resets the stack's calories to a whole unit and decrements the
   count with a native `dec DWORD PTR [rcx+0x20]`. By the time anything looks at the stack again the count and the
   calories agree. Vanilla settles in one lump at `progress == 1`, at which point the meal is already over.

3. **A crafting session asks the repair to look at every stack immediately.** `CraftingOperation.ConsumeMaterialsUsedForCrafting`
   is patched with a Postfix that calls `StackContentSync.SyncInventory("crafted")`, which reconciles every entry with
   `immediate = true` - the "no waiting for the numbers to settle" path. Mid meal, that reads the stack as
   `0.01 units spread over 12`, and the collapse branch of `Normalize` answered it with `stack.m_Units = 1`. Eleven
   pies were destroyed in that one line.

The weight symptom is the same shared field seen from the other side: the game draws a food stack as
`units * weight of one unit * calorie share`, so lowering the one unit's calories lowers the weight of the whole pile.

## Evidence

The log states both halves of it:

```
[19:12:18.936] Stack content: GEAR_CookedPiePredator held 0.01 units spread over 12, collapsed to one (crafted)
               [units=1 cal=12/2000 own=0.300 item=0.000 single=0.000]
[19:07:14.xxx] Consolidate: GEAR_CookedPiePredator took 1 whole unit(s), now holds 2..6
[19:02:2x.xxx] [Ledger] CookedPiePredator: progressive meal armed :: calories=95.9
[19:02:2x.xxx] [BannockConsume] CookedPiePredator configured: duration=10.867s passes=4/8 kit='pie_meatbig'
```

The stack was built by the consolidation sweep minutes earlier, which is why it existed as twelve units at all: the
game keeps every pie apart, this mod joins the whole ones. The meal then ran for 10.87 s - a long window for a
crafting action to land in - and the collapse happened at the moment of the craft.

## Fix

- `Patches/PlayerManager_UseFoodInventoryItem_OneUnitMeal.cs` hooks `PlayerManager.UseFoodInventoryItem` (the call that
  remembers which item the player is eating) and, for a food stack holding more than one unit, splits one unit out
  before the meal starts: the pile shrinks by one, the part becomes the meal's subject. `ConsumptionLedger` then pays
  a single-unit item, which is exactly the state the game's own end-of-meal code expects, so the weight symptom and
  the repair race both lose their subject.
- `StackContentSync.TryHandOneUnitToMeal` does the split with the calories kept whole on both sides and reads the
  result back; a mismatch restores the stack and leaves the meal on the original pile rather than eating a wrong one.
- The collapse branch of `Normalize` no longer writes a count of one. `StackContentSync.Unstack` turns a stack whose
  units cannot be accounted for into that many separate pieces, so no repair path can destroy units again - the worst
  case is a pile of single items the sweep can join later.
- The consolidation sweep skips the item the running meal is paying against (`IsMealSubject`, checked for both the
  emptied stack and the stack it would join). Without that guard a merge could empty the very item `m_FoodItemEaten`
  points at in the half second before the first bite lowers its calories, and the payment would land on the pile.

## What this does not change

Eating a single unit, or eating anything that is not stacked, still goes through `UseFoodInventoryItem` untouched and
the meal works exactly as the game and the animation mod wrote it. Powder and liquid stacks keep their branch of
`Normalize`; the collapse only ever applied to them and now hands out pieces instead of deleting units.

## Checking a future build

Start a meal on a stack of at least five pies and immediately craft something. Expected: the pile drops by exactly one
at the moment the meal starts, the eaten item shows one unit's worth of calories going down, the remaining pile keeps
its count and weight, and `Latest.log` carries one `Meal split: ... took one of N units for the meal (eat started)`
line. Repeat with sleeping instead of crafting, and with a stack of cured meat.
