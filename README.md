# Debuff Order

A Dalamud plugin for FFXIV that reorders the game's own **Status Info (Enfeeblements)** bar by time remaining, so the debuff about to expire is first.

- Shortest timer on the left (or right — your choice).
- No-timer debuffs that land together with a timed one (e.g. Beyond Death + Allagan Field) stay directly to its left.
- The most recently applied debuff is drawn slightly bigger so you can spot it (size adjustable).
- Only moves the existing icons; tooltips stay correct, and everything goes back to normal when disabled.

## Install

1. In game: `/xlsettings` → **Experimental** → **Custom Plugin Repositories**, add:
   ```
   https://raw.githubusercontent.com/kako5555/DebuffOrder/main/pluginmaster.json
   ```
   Tick **Enabled**, then **Save and Close**.
2. `/xlplugins` → search **Debuff Order** → Install.

## Use

`/debufforder` opens settings. `/debufforder toggle`, `/debufforder left`, `/debufforder right` also work.
