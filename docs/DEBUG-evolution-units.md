# Evolution units - a stack that dries into one item

## Symptom

100 herb leaves (`GEAR_HerbLeavesHarvested`) were stacked and dropped on the ground. Three game days later the pile
was gone and a single dried leaf (`GEAR_HerbLeavesDried`) stood in its place. No log line mentioned a split, a
removal or a repair: from the mod's point of view the items never moved.

The stack itself was built by this mod - the prefab is a ModComponent item with `UnitsPerItem: 2` - and the world
pile held 100 units. The dried leaf is defined without a stackable component at all, which is the first hint that the
count could not survive the change.

## Root cause

Drying is `Il2Cpp.EvolveItem`, not a decay type. `ModEvolveBehaviour` only maps onto it:

```
herbleavesharvested.json  ModEvolveBehaviour { TargetItemName: GEAR_HerbLeavesDried, EvolveHours: 72, IndoorsOnly: true }
EvolveMapper.cs:21-26     sets m_ForceNoAutoEvolve, m_GearItemToBecome, m_RequireIndoors, m_StartEvolvePercent, m_TimeToEvolveGameDays
```

`ModEvolveBehaviour` carries three data fields and has no update loop. The timer lives in `EvolveItem.Update`
(RVA `0x823F10`), which compares `m_TimeSpentEvolvingGameHours` against `m_TimeToEvolveGameDays * 24f` and calls
`DoEvolution` (RVA `0x824C70`).

`DoEvolution` handles exactly one gear item:

```
mov rcx,[rsi+0x28]                  ; m_GearItemToBecome
call UnityEngine.Object.GetName
call GearItem$$InstantiateGearItem  ; the only instantiation in the whole method, no units argument
...                                 ; condition, m_BeenInPlayerInventory, m_HarvestedByPlayer copied over
call Transform$$SetPositionAndRotation
```

Then it discards the source: `Inventory.DestroyGear` when `m_InPlayerInventory`, `Container.RemoveGear` when
`m_InsideContainer`, `GearManager.DestroyGearObject` otherwise. Between `0x824C70` and `0x82531F` there is no
backward jump and no read of `GearItem.m_StackableItem` (`+0x230`) or `StackableItem.m_Units` (`+0x20`).

So the count is not lost by a repair, a merge or a save: the evolution path never asks how many units were in the
stack, it spawns one item and destroys a hundred. The target prefab having no `ModStackableBehaviour` means even a
corrected spawn has nowhere to keep the count until something adds a component to it.

`CanEvolve` (RVA `0x824650`) only lets the timer run while the item is neither in the bag nor in a container, but the
threshold check in `Update` runs before it. A pile that has finished ageing and is picked up therefore evolves on the
frame it enters the bag and loses the same 99 units, through the inventory branch instead of the ground one.

## Evidence

- `D:\code\Csharp\The_Long_dark\dump255\dump.cs:50362` - `EvolveItem` fields, including `m_GearItemToBecome` `0x28`
  and `m_GearItem` `0x40`; `dump.cs:54709` - `StackableItem.m_Units` `0x20`.
- Disassembly of `EvolveItem.DoEvolution`, `EvolveItem.Update` and `EvolveItem.CanEvolve` (`tld_disasm.py`); the
  method body contains exactly one `GearItem.InstantiateGearItem` call site.
- `Mods\Indoors_Greenery_DLC.modcomponent\auto-mapped\herbleavesharvested.json` (goal) and `herbleavesdried.json`
  (no `ModStackableBehaviour`) - the herbs come from a modcomponent, not the base game: their names do not appear in
  `global-metadata.dat`, `stringliteral.json`, `GameAssembly.dll` or any installed DLL except this mod's own list.
- `StackableMapper.cs:17-28` is the only place that adds a `StackableItem`, and it is skipped for a prefab without the
  behaviour - which is why the evolved item cannot hold a count on its own.

## Fix

`Patches/EvolveItem_DoEvolution_PreserveUnits.cs` hooks `DoEvolution` with a Prefix. Before the game destroys the
source, it spawns the target prefab once, gives it the units the game is about to throw away minus the one the game
will evolve itself (`units - 1`), copies the source's normalised condition and puts the copy where the source currently
is - bag, container or ground. `DisableDecay.TryEnsureStackable` adds the component when the prefab has none, the same
component this mod already gives `GEAR_HerbLeavesDried` through `Config.AddStackableComponent`.

Two shapes are deliberately left to the game and reported at `Always` level instead:

- a target with `FoodItem`, `LiquidItem` or `PowderItem`: those state one unit's worth of content, and a count written
  on top of it reads as a partly filled stack to `StackContentSync`. Nothing in the base game evolves such a prefab,
  so the branch exists to keep a surprising modcomponent from creating a wrong stack rather than to be used.
- an evolution that happens while the source is the item being inspected: that branch of `DoEvolution` does not
  destroy the source, so a copy would duplicate it.

The Prefix cannot throw: `Update` reaches `DoEvolution` from a per-frame threshold test, so an escaping exception would
repeat every frame. The whole body is wrapped, and every early return is a case where nothing is written.

## What this does not change

The game still evolves exactly one unit into one target item, with the same condition and the same place; the copy
only accounts for the units that used to disappear. Powder and liquid stacks are untouched.

## Checking a future build

Drop a stack of N herb leaves, wait out the 72 game hours, and count: one pile of N dried leaves (or N separate dried
leaves if a different mod's prefab has no stackable component), never one. The same check applies to any curing
storage: a stack of N hides in a curing box comes out with N pieces.
