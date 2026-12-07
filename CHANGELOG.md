# Changelog

All notable changes to **ImprovedBots** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.2.1] - 2026-12-06

### Changed
- Multiplayer bot management (editing/assigning Loadouts, editing Auto-build config/presets, and changing the Corpse Loot Range mod setting) now requires Barotrauma's **Manage Bot Talents** permission or server owner. Live bot orders (**Gear up** and **Loot corpses**) remain usable by any alive crew member.
- Added localized permission tooltips across all 13 official Barotrauma languages and updated multiplayer documentation.

## [0.2.0] - 2026-12-06

### Added
- **Loot Corpses** order in the Extended Command Menu (under *Looting* / *Loot*) allowing bots to automatically search dead human corpses and monsters for valuable items and move them into tagged containers or drop-off storage.
- Steam Workshop preview thumbnail (`docs/images/workshop-preview.png`) and formatted Steam Workshop description (`docs/steam-workshop-description.bbcode`).

### Changed
- Updated repository and author links to `cuisinart0/improved-bots` and added a direct GitHub repository link in Workshop and README documentation.
- Updated `publish-workshop` workflow to automatically deploy the Steam Workshop preview image and BBCode description on release.

## [0.1.0] - 2026-12-06

### Added
- **Extended Command Menu**: Radial command wheel for issuing custom AI orders without cluttering Barotrauma's built-in order list.
- **Bot Loadouts & Gear Up**: Per-bot loadout presets, automatic gear-up behavior, and persistent crew loadout management across rounds and campaigns.
- **Auto-Build, Quality Builders & Deconstruction**: Smart crafting queue automation, skill-aware quality item crafting, and automated deconstruction orders.
- **Localization**: Full `<infotexts>` translations across all 13 official Barotrauma languages.
- **Build & Release Tooling**: `mise` task runner, automated GitHub Releases, and Steam Workshop publishing pipeline.

[Unreleased]: https://github.com/cuisinart0/improved-bots/compare/0.2.1...HEAD
[0.2.1]: https://github.com/cuisinart0/improved-bots/compare/0.2.0...0.2.1
[0.2.0]: https://github.com/cuisinart0/improved-bots/compare/0.1.0...0.2.0
[0.1.0]: https://github.com/cuisinart0/improved-bots/releases/tag/0.1.0
