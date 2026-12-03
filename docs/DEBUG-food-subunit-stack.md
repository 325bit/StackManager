# Food stack below one unit - a stack that no repair can reach

## Symptom

After butchering ptarmigan carcasses in a batch, the save holds ptarmigan meat as a stack of three
and four units whose total is under one kilogram. The rule this mod implements says only whole units
may stack, so a stack of four must weigh four kilos and a stack of three must weigh three.

The save (`sandbox3`, written 2026-12-03 14:17:56) states it directly. Five food stacks are partial
per unit, and every one of them is below a single unit:

| prefab | units | cal/unit | cal total | total | weight |
|---|---|---|---|---|---|
| `GEAR_RawMeatPtarmigan` | 4 | 39.19 | 500 | 156.7 | 0.31 kg |
| `GEAR_RawMeatPtarmigan` | 3 | 69.03 | 500 | 207.1 | 0.41 kg |
| `GEAR_RawMeatPtarmigan` | 3 | 155.69 | 500 | 467.1 | 0.93 kg |
| `GEAR_CookedFishcakes` | 4 | 28.43 | 250 | 113.7 | 0.46 kg |
| `GEAR_AnimalFat` | 2 | 406.00 | 900 | 812.0 | 0.90 kg |

36 food stacks in the inventory carry more than one unit; the other 31 are whole, and **no stack
above one unit is partial**. The boundary is not a coincidence, see the root cause.

## Root cause

Two independent gaps, one that lets a partial stack be built and one that makes it permanent.

### 1. Nothing repairs a stack that holds less than one unit

`StackContentSync.Normalize` rebuilds a stack from the amount it holds - whole units stay, the
leftover becomes its own piece - but it gives up before that when the amount does not cover a single
unit:

```
if (whole < 1) return true;      // StackContentSync.cs:1117
```

The comment above it says the count is left alone "so a broken save cannot be turned into a missing
item here", which is the right instinct for a piece that was *eaten* down, and the wrong one for a
stack that was never legitimate. All five stacks in the table are below one unit, so every pass of
the idle check reaches `Normalize` and returns there - silently, which is why the log holds no line
for them at all. They are loaded, visited, skipped and written back, session after session.

`MarkLoaded` is what makes them reach that point: it stores `float.NaN` as the last seen amount when
`IsInStep` disagrees, so the first sweep after a load always treats the stack as changed and asks for
a repair. The repair runs and declines.

### 2. The merge guards never ran for the stacks that were built

A stack of four that holds one piece's worth of calories is what a merge produces when it raises the
unit count of a stack that was a *part*: `GetClosestMatchStackable` and the two `AddToExistingStackable`
prefixes exist for exactly this case, and `FoodStackingRules` describes the outcome in its own words -
"sixty six whole pieces merged into a piece with a bite taken out of it gave sixty seven units carrying
the calories of the one".

The log for the whole session counts what those guards did:

| guard | message | occurrences |
|---|---|---|
| `KeepsOutOfStack` | `is partial, keeping it out of the stack` | 6 |
| `RefusesToTakeUnits` | `is partial, keeping other units out of it` | **0** |
| `AreInterchangeable` | `Merge refused: ... is not the same unit` | **0** |
| `Clamp` | `held ... cut back to` | **0** |

Six refusals of an item that wanted to *enter* a stack, and not one refusal of a *target*. Yet the
save holds five stacks that only exist because something merged into a partial target. Every guard in
`FoodStackingRules` opens with the same line, and it is the only way to reach the partial check
without leaving a line behind:

```
if (!AddedStackables.Contains(stack)) return false;   // FoodStackingRules.cs:82 and :110
```

So the targets were not in the registry, and a component this mod made but never registered is
invisible to `KeepsOutOfStack`, `RefusesToTakeUnits` **and** `CanStackItems` at once - the merge is
not refused, not logged, and not repaired, because `Reconcile`/`Settle`/`Clamp` all start with the
same `Contains` test.

The registry has one path that can leave a food component behind: `GearItem_Deserialize` only claims
a component back for `IsManagedItem`, and that predicate only knows `MaxWeightStackItems` - seven
powder and liquid names, no food:

```
GEAR_CookingOil, GEAR_Flour, GEAR_OatsTin, GEAR_Salt, GEAR_SaltBag, GEAR_SugarA, GEAR_GunpowderCan
```

The other half of the hole is on the incoming side. `StripFromPartialUnit` removes the component from
every partial single unit at load (91 `Unstackable` lines this session), and 40 of the 108 food items
in the inventory now carry no `StackableItem` at all. `KeepsOutOfStack` returns `false` for those on
the stated assumption that "items without a component cannot be merged by the vanilla entry points
anyway" - an assumption this mod's own code contradicts, since `PlayerManager_TryAddToExistingStackable`
and `Container_AddToExistingStackable` both carry a branch for exactly that case.

## Evidence

- Save: the five stacks above, all below one unit, all with a per-unit value equal to a single piece
  rather than to the prefab's `m_CaloriesTotal`.
- Log, `14:12:55`: 10 `AddStack FOOD` and 8 `Unstackable` for `GEAR_RawMeatPtarmigan` - the load
  strips the component off partial singles and leaves them as plain gear.
- Log, `14:17:28.956`: `Stack content: GEAR_RawMeatPtarmigan now holds 4 whole units instead of 3.99`
  - a stack was already carrying 1995 cal over three units before the batch butcher began, so the
  damage predates this session.
- Log, `14:17:29`-`14:17:37`: seven `Stack split ... (idle check)` lines, all of them on stacks whose
  per-unit value exceeds the prefab's total (625, 640, 546, 630, 470, 320, 282 cal). `Clamp` would
  have cut each of those to 500 and never logged, so the splits prove `Settle` reached `Normalize`
  without passing `Clamp` - the path `PlayerManager_TryAddToExistingStackable.Postfix` takes.
- Log, `14:18:10` and `14:18:39`: `Container_Sorter` merges into existing stacks and rolls three and
  then ten of them back because "the stack weight and the count do not match". It only runs after the
  save was written, so it did not create these stacks, but it confirms a third party is merging into
  these stacks with rules of its own.
- Arithmetic: every split is consistent with "the merge keeps the amount of one of the two sides and
  only raises the count" - `held 1.13` into `1 full + 66`, `held 1.28` into `1 full + 141`,
  `held 1.88` into `1 full + 439` all start from a two unit stack holding 500 cal plus one piece of
  65, 140 and 440 cal.

## Fix

1. `FoodStackingRules.IsOwnStack` answers for food by what it holds (`m_FoodItem != null`, while the Max Weight
   Food Stackable setting is on) instead of by the registry alone. `KeepsOutOfStack`, `RefusesToTakeUnits`,
   `StackableItem_CanStackItems`, `GearItem_Deserialize`'s claim-back and the three repair entry points
   (`Clamp`, `ReconcileStack`, `SettleStack`) all use it now, so a stack that arrived with a component the
   registry never saw is guarded and repaired like one built in this session.
2. `KeepsOutOfStack` no longer returns early for an item with no component. A part without one still merges into a
   stackable target, so it is judged by its content.
3. `Normalize` collapses a stack of several units holding less than one unit into a single unit, keeping every
   calorie. That is what repairs the five stacks already in the save; the old `whole < 1` return is gone.

Powder and liquid keep the registry test where it belongs: `IsManagedItem` still names the seven configured
entries, and only those are claimed back on load.

## What this does not change

Powder and liquid keep the registry test they have: the seven names in `MaxWeightStackItems` are the
only ones `IsManagedItem` claims back today, and they are the only ones whose content is stored as the
total of the stack. `TotalUnits`, `IsInStep` and `Clamp` are untouched, so a stack of whole units
still behaves exactly as it does now.

## Checking a future build

Load the affected save and open the inventory: the five stacks have to be one piece each, and their
calories must not have changed (156.7, 207.1, 467.1, 113.7, 812.0 in total). Each of them logs one
`Stack content: ... held 0.31 units spread over 4, collapsed to one (idle check)` line the first time
it is seen. Then butcher a carcass and confirm the log holds no `Stack split` line whose stack ends up
below one unit.
