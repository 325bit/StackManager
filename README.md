# Stack Manager

A stacking mod for **The Long Dark**, replacing [Better Stacking](https://github.com/ds5678/Better-Stacking) by ds5678.

Stack Manager makes the game stack the items it normally keeps apart — food above all — and keeps every stack
honest: weights, contents and recipe requirements stay correct after a merge, a split, a drop or a crafting session.

## Features

**Stacking**

- Food stacks. Full portions of the same food merge into a single inventory entry.
- Partly eaten food never joins a stack. A 0.5 kg piece of a 1 kg pie stays on its own, next to a stack of whole 1 kg pies.
- Cooking ingredients stack: flour, salt, salt bag, sugar, oats tin, cooking oil, gunpowder can.
- Dried pelts, hides, guts, leather, saplings and herbs stack.
- Carrots, potatoes, stump remover, matches, painkiller and antibiotic bottles, coffee tins and green tea packages stack.
- Beehives, yeast and tape rolls stack.
- Food only merges with food of the same freshness, and the better of the two is kept.
- Merging keeps the highest condition. Coffee tins, green tea packages and potatoes are held at 100% condition,
  carrots at 50%.

**Correct amounts**

- Every stack shows the weight of what it actually holds, and splitting one hands back pieces that each weigh right.
- Crafting and cooking draw from the lightest stack first.
- A recipe takes what it asks for. A 10 kg stack of meat minus a 0.5 kg recipe leaves 9 kg stacked plus a separate
  0.5 kg piece.
- Stacks saved by an older version are corrected when the save loads.
- A stack left in a curing box keeps its count through a save, and a cured stack comes out with every piece intact.
- A curing box takes the pieces of a stack that fit instead of refusing the whole stack, and the rest stays in the
  backpack as its own stack.
- Salt bags keep their count when a curing box tops up its salt store from them, and a bag of salt is never measured
  against the box's meat space.
- Two stacks that carry their amount in one place - a powder or a liquid - merge into the sum of what they hold,
  instead of one of them being scaled up to the other's unit count.
- A piece that is not whole never takes other pieces in, so a part cannot leave a stack claiming more than it holds.
- A stack that dries, cures or otherwise turns into another item keeps every unit: 100 herb leaves become 100 dried
  leaves, not one.
- Eating a stack splits off one portion first, so a meal takes one pie out of twelve instead of draining the pile.
- An insulated flask takes the bottles of a stack that fit instead of refusing the whole stack, and the flask's
  weight and contents are redrawn the moment a drink takes one out.

**Interface**

- A stacked liquid container shows its volume instead of an unreadable unit count on top of it.
- Settings live in the ModSettings menu; the item lists live in `config.json`, and anything missing can be added to
  `StackManager_AddItems.txt` without touching the mod.

## Requirements

- The Long Dark 2.x (IL2CPP build)
- MelonLoader 0.6.1 or newer
- [ModSettings](https://github.com/dommrogers/ModSettings)
- [ComplexLogger](https://github.com/Arkhorse/ComplexLogger)

## Installation

1. Install MelonLoader and the two dependencies above.
2. Put `StackManager.dll` into `TheLongDark/Mods`.
3. Start the game.

## Settings

| Setting | Default | Effect |
|---|---|---|
| Add Stackable Behaviour | On | Stacking for the items listed in `config.json`. Takes full effect after a restart |
| Set to max condition | Off | Merged stacks are pinned to 100% condition instead of the higher of the two items |
| Max Weight Food Stackable | Yes | Only whole portions of food, ingredients and gunpowder stack. **No** turns that stacking off |
| Keep carcass pieces apart | No | **No** repairs a stack after the meat has joined it. **Yes** keeps every piece out of the stacks until the carcass is done, at the cost of a few grid slots for a few seconds |
| Debug Logging | No | Writes every merge, split and correction to `MelonLoader/Latest.log` |

## Configuration

`Mods/StackManager/config.json` holds four item lists:

| List | Contents |
|---|---|
| `STACK_MERGE` | Items that stack and keep the best condition |
| `Advanced` | Items whose stacks are always held at 100% condition |
| `AddStackableComponent` | Items that receive stacking from scratch |
| `MaxWeightStackItems` | Food, cooking ingredients and the gunpowder can — whole portions only |

An update only adds entries to these lists. What is already in the file stays as written, and a timestamped copy is
kept next to it, so a name removed on purpose does not come back.

### Adding your own items

`Mods/StackManager_AddItems.txt` is for items the lists above do not cover. It is created on the first start and read
on every start; write one prefab name per line:

```
#非液体
GEAR_Charcoal

#液体/重量可变
GEAR_SomeLiquid
```

- Under `#非液体` the item gets ordinary stacking: whole units merge and the better of the two conditions is kept.
- Under `#液体/重量可变` it gets whole-portion stacking, for liquids and for anything whose weight per unit can
  change. Only a full unit joins a stack, and a recipe can take part of one without spoiling the rest. Whole units
  of one item are also joined back into a single stack, which is how a pile of portions becomes one pile.
- A portion heavier than one unit - a carcass can hand out 1.5 kg of meat in a single item - is turned into whole
  units plus a leftover, so 1.5 kg becomes 1.0 kg and 0.5 kg instead of one item claiming to be two units.
- A line starting with `#` is a note and a blank line is ignored, so the file can be kept commented. Names have to
  match the game's spelling exactly, including case.
- The file is only read, never written: deleting a line takes the item out again on the next start.

## Version

1.4.9 — see [ChangeLog.md](ChangeLog.md).
