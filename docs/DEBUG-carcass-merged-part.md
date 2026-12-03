# A carcass part merged into a stack takes a whole unit with it

## Symptom

Butchering two rabbits of about 1.4 kg and 1.5 kg leaves three grid slots instead of the four the numbers call for:
one slot claiming a single unit, plus the 0.40 and 0.50 kg leftovers. The pile is one whole unit - 1.0 kg - short,
and the shortfall is stable: it repeats on every pair of rabbits, and it grows with the number of carcasses.

## What is not happening

Five earlier releases looked for an item that went missing and never found one, because nothing goes missing. A run of
the full probe matrix (`[R6]`, one session, three carcasses) recorded zero `Inventory.DestroyGear` calls, zero
`RemoveGear` calls and zero container merges for rabbit meat over the whole session. Every merge went through
`PlayerManager.TryAddToExistingStackable`, and every one of those raised the target's unit count by exactly one.

The unit that disappears is not destroyed. It is divided away.

## The award path

`Panel_BodyHarvest.TransferGearFromCarcassToInventoryByWeight` hands meat over one whole unit at a time:

```
180992f90  loop head        while (remaining > oneUnit)
180993062  call             PlayerManager.InstantiateItemInPlayerInventory(prefab, units: 1, condition, flags: 0)
18099306e  sub rbx, rdi     remaining -= oneUnit
180993101  comiss xmm8,xmm6 if (1.0 > scale)      ; the last piece is a part
180993117  mulss  xmm6,[rax+0x2c]                 ; scale * FoodItem.m_CaloriesTotal
18099311c  movss  [rax+0x28],xmm6                 ; written onto the RETURNED item
```

`scale` is `remaining / oneUnit`, so for the leftover of a 1.46 kg carcass it is `0.46`. The write at `18099311c` is
correct for a prefab that was just instantiated. It is wrong when the award call merged instead of instantiating,
because `PlayerManager.InstantiateItemInPlayerInventory` returns the existing stack in that case
(`180ceb74d: rbx = [rsp+0x58]`, the out parameter of `TryAddToExistingStackable`). A stack of whole units is then told
that one unit is worth `0.46 * 500 = 230` calories.

Food states the amount of a single unit and the game multiplies it by the count, so the stack now describes
`3 * 230 / 500 = 1.38` units while claiming three. The repair that follows divides by that amount and keeps only the
whole part of the result - two units - and hands the remaining fraction out as a piece. The third unit is gone, and it
was never anywhere else.

## Evidence

Second carcass of the probe run (`want=1.927`):

```
19:30:58.994  P2 OUT result=1 target=-565792 tgtunits=2 tgtcal=500/500
19:30:58.997  P2 OUT result=1 target=-565792 tgtunits=3 tgtcal=500/500   <- the part joined as a unit
19:30:59.000  P9 BAG slot=480 bagid=-565792 cal=464/500 units=3          <- its share overwrote the stack
19:31:00.278  P6 NORM units=3 cal=464 content=463.6 total=2.782
19:31:00.286  Stack split: held 2.78 units worth, now 2 full + one 391 cal piece
```

`464/500 * 3 = 2.78`, and `2.78 - 2 = 0.78` is handed out as a piece the player never earned. With the numbers from
the report the same arithmetic reads `250/500 * 3 = 1.5`, giving one whole unit instead of two - the exact 1.0 kg the
player describes.

The part is invisible to the merge rules at the moment it joins. `P2 IN` records `cal=500/500` for it, because the
share is written after the award call returns, so `IsPartialUnit` cannot see it and `RefusesToTakeUnits` has nothing to
refuse.

## Fix

The write lands about a millisecond after the merge, so the sweep that follows sees a stack whose count did not move
and whose amount is short - a state no other writer produces, but only if the count at merge time was recorded. A
before/after comparison inside the sweep cannot recover it: the merge hook runs `EnsureSynced` itself, which stores
`units=3, content=500` as the fresh baseline, and the next sweep then finds the count unchanged.

`StackContentSync` therefore keeps `s_MergeNotes`, keyed by the target's instance id, holding the unit count the stack
carried at the moment its count rose with the amount unchanged - the merge signature - for one second. When a sweep
finds that same stack stating less than one unit's worth of calories while the note is still fresh, the share that was
written over it is `content / UnitContent`.

`StackContentSync.RepairSplitMerge` then puts the stack back: count and calories to the whole units the note records,
the share instantiated as its own item with `share * m_CaloriesTotal`, component stripped, placed where the stack
lives. The part keeps the amount it arrived with, so the repair moves nothing between the two items - it only prevents
the division.

Two outcomes are possible and both are covered:

- the part can be instantiated: the stack is back to whole units, the part exists as a separate item;
- no copy can be made: the count still comes back down and the calories are set to one unit's worth, so the player
  keeps every whole unit. Only the share is lost, which costs less than a whole unit, and the line is raised at
  `Always` so it can be reported.

The note is read only by `StackContentSync.SettleMergedNotes`, which `Panel_BodyHarvest_AwardSettle` calls at the end of
`Panel_BodyHarvest.TransferGearFromCarcassToInventoryByWeight` - the first moment the award's write is readable and the
last moment before the player can act on the stack. Every other look at the stack is refused the note, because between
the merge and that write the stack is still whole and would spend the note a millisecond too early.

Being one-shot against a single settle pass is also what keeps a bite out of the repair. After the award has finished,
a stack that took whole units in and nothing else is an ordinary stack, and eating from it lowers its calories in
exactly the way the award's write does. A note that outlived its award would let that bite borrow the repair and hand
back a part that was never eaten, duplicating the meat. Notes are also dropped when they go stale after one second, so
a merge whose award call never reaches the settle pass leaves nothing behind.

## The alternative: keeping the pieces apart

The repair above treats the effect. The cause is that the award call is allowed to answer with an existing stack at
all, and `Keep carcass pieces apart` removes that permission for the length of one award:
`PlayerManager_InstantiateItemInPlayerInventory_KeepApart` sets `InventoryInstantiateFlags.DoNotStack` on every award
call made between the prefix and the postfix of `TransferGearFromCarcassToInventoryByWeight`
(`Panel_BodyHarvest_AwardSettle`), and `CarcassAward` holds that span.

The game itself honours the flag: `PlayerManager.InstantiateItemInPlayerInventory(GearItem, ...)` at `0x180ceb721`
tests bit 2 of the flags and jumps over the merge call entirely, so every piece is created as its own item and the
share the award writes for the last part lands on that part, where it belongs. The whole units are then joined by
`ConsolidateWholeUnits`, which moves counts and never rewrites calories.

The trade is grid slots: a carcass of three units briefly shows three entries instead of one, until
`ConsolidateGraceSeconds` has passed and the sweep joins them. That is why the mode is off by default and why
`CarcassAward` stamps its span with the frame it opened in - an award that throws would otherwise leave every later
item of that frame out of its stacks.

## What the repair does not touch

- The award path itself is not patched. `m_MeatAvailableKG` is still decremented by the requested weight, which stays
  correct because the requested weight is what the carcass actually gave up.
- The split in `Normalize` is unchanged. Any stack whose amount is shorter than one unit per unit, without a recorded
  merge, is still split the way it always was.
- Container merges are unchanged: `Container_AddToExistingStackable` is a separate entry point and the probe run
  recorded no container merges for rabbit meat.
- Powder and liquid are not recorded at all: they state the total of the stack, so a merge on one of those has to move
  the amount with the count, and `ApplyMerge` already does that.
