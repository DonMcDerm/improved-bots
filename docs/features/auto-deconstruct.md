# Auto Deconstruct

## Overview
Adds two independent checkboxes to Barotrauma's native Mod Settings menu:
1. **Auto-Deconstruct Empty Ammo Boxes** (`improvedbots.autodeconstruct.emptyammoboxes`, default `false`) — idle bots automatically move empty ammo boxes to a deconstructor and deconstruct them.
2. **Auto-Deconstruct Delivery Crates** (`improvedbots.autodeconstruct.deliverycrates`, default `false`) — automatically marks empty item delivery crates in `Item.DeconstructItems` so bots with the vanilla cleanup/deconstruct order handle deconstructing them.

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
- `AutoDeconstruct/AutoDeconstructCoordinator.cs` — Scheduled every `2.0s` via `UpdateScheduler` (`TaskScope.InRound | TaskScope.Authority`), queries `ItemIndex` by tag, marks eligible items in `Item.DeconstructItems` (so vanilla cleanup/deconstruct orders handle crates and won't put them back on shelves), and assigns `AutoDeconstructObjective` to available idle bots for empty ammo boxes.
- `AutoDeconstruct/AutoDeconstructObjective.cs` — Low-priority (`RunPriority - 1`) `AIObjective` that delegates to `AIObjectiveDeconstructItem` for empty ammo boxes and drops the item if deselected.

## In-Game Test Scenarios
- `autodeconstruct.empty_ammo_box` — Verifies an idle bot deconstructs an empty `coilgunammobox` while leaving a full `coilgunammobox` untouched.
- `autodeconstruct.delivery_crate` — Verifies an empty `metalcrate` is auto-marked in `Item.DeconstructItems` and deconstructed by a bot with the vanilla `deconstructitems` order while leaving a non-empty `metalcrate` and a `cargomission`-tagged `metalcrate` unmarked and untouched.
