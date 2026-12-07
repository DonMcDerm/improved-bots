# Auto Deconstruct

## Overview
Adds two independent checkboxes to Barotrauma's native Mod Settings menu allowing idle bots to automatically deconstruct:
1. **Auto-Deconstruct Empty Ammo Boxes** (`improvedbots.autodeconstruct.emptyammoboxes`, default `false`)
2. **Auto-Deconstruct Delivery Crates** (`improvedbots.autodeconstruct.deliverycrates`, default `false`)

Both settings use `SettingSyncMode.ServerAuthority` and require `BotPermissions.CanManageBots(client)` in multiplayer.

## Eligibility Rules
- **Empty Ammo Boxes**: Items on the crew's allowed submarines (`Submarine.MainSub` and connected same-team subs) with tag `ammobox` and `Condition <= 0f`.
- **Delivery Crates**: Items on the crew's allowed submarines with tags `crate` and `allowcleanup`, without `cargomission`, whose `OwnInventory` is empty.
- **Common Guards**:
  - `AllowDeconstruct` must be `true`, and item must not require another item to deconstruct.
  - Item must not be ignored (`OrderedToBeIgnored`, `NonInteractable`, `NonPlayerTeamInteractable`, `IsHidden`), inside a `Deconstructor` or `Fabricator`, held/owned by a character, or in a burning hull.
  - At least one accessible `Deconstructor` on the allowed submarines must be able to accept the item.

## Architecture
- `Core/AutoDeconstruct/AutoDeconstructConfig.cs` — Defaults and scan/cooldown intervals.
- `AutoDeconstruct/AutoDeconstructSettings.cs` — Registers the two `BooleanSetting`s in `ISettingsService` and provides testing overrides.
- `AutoDeconstruct/AutoDeconstructCoordinator.cs` — Scheduled every `2.0s` via `UpdateScheduler` (`TaskScope.InRound | TaskScope.Authority`), queries `ItemIndex` by tag, marks eligible items in `Item.DeconstructItems` (so vanilla cleanup does not put them back on shelves), and assigns `AutoDeconstructObjective` to available idle bots.
- `AutoDeconstruct/AutoDeconstructObjective.cs` — Low-priority (`RunPriority - 1`) `AIObjective` that delegates to `AIObjectiveDeconstructItem` and drops the item if deselected.

## In-Game Test Scenarios
- `autodeconstruct.empty_ammo_box` — Verifies an idle bot deconstructs an empty `coilgunammobox` while leaving a full `coilgunammobox` untouched.
- `autodeconstruct.delivery_crate` — Verifies an idle bot deconstructs an empty `metalcrate` while leaving a non-empty `metalcrate` and a `cargomission`-tagged `metalcrate` untouched.
