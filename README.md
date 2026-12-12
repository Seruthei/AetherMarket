# AetherMarket: market board selling, undercutting and gil making for FFXIV

A Dalamud plugin for Final Fantasy XIV (FFXIV) that sells what's in your bags and keeps your retainers' listings the cheapest
on the market board, with guards that stop a bad price drop instead of dumping your items. **Make gil** finds what's worth
crafting, gathering, venturing or buying on your world, and the **GC seals** page finds cheap gear to turn in.

**[Install it](#install)** with one link, or **[join the Discord](https://discord.gg/UsTnrZvrsK)** for help, update news, bug
reports and ideas.

![AetherMarket repricing a retainer's listings, with one big price drop held back for approval](images/listings.png)

> **Early version.** Look at the Sell page before your first run: it shows everything a run would list, take back and sell
> to the NPC. `/am read` does a run that only looks and changes nothing.

> **At your own risk.** This automates gameplay, which is against the game's terms of service. Dalamud's official repository
> wouldn't accept it.

## Why AetherMarket

- **Guards, not dumping.** A drop that's too big, below what the item usually sells for, or caused by one bait listing is held
  back and flagged for you to approve. Your own retainers never count as competition.
- **Sells your bags by your rules.** A sell list with a floor, ceiling or fixed price, lot size, how many to keep and how many
  listings to have up. Category rules for everything else, and junk goes to the NPC.
- **Item icons everywhere**, so you can see at a glance what's going on.
- **Prices from your world.** Universalis fills in between runs, and you choose which data centers it looks at.
- **Low spending limits.** Anything that buys by itself starts at 10,000 gil per purchase and 50,000 per trip, so it can't burn
  through your gil.

## A look inside

The pictures use made-up prices and retainers. The items, icons and recipes are the game's own.

### See it before it happens

The Sell page shows what the next run lists, and about what for, before anything happens:

![The Sell page: new listings for the next run, what each item is worth, and one item going to the NPC](images/sell.png)

### Watch the gil come in

The Sales page charts every sale: your total against the time before, a running total, a bar for each day, and which
retainer earned what. Pick a week, a month or all of it, and hold the mouse over a chart for the exact figures:

![The Sales page: gil earned over 30 days, the average per day, a running total chart, a bar for each day and a ring showing each retainer's share](images/sales.png)

Further down are your best earners, how fast things sell, and the days and hours they sell at:

![Best earners ranked by gil, a chart of how long things took to sell, and a grid of sales by weekday and hour](images/sales-more.png)

### Know what's worth a retainer slot

Each item shows how long it was listed before it sold and its **gil per day**: the gil it sold for divided by the days
it took up a slot. A cheap item that sells in hours can beat an expensive one that sits for a week:

![The Sales list: each item's gil, sales, units, how long it was listed and its gil per day](images/sales-items.png)

### Seventeen ways to make gil

**Make gil** looks at prices on your world and around you, and ranks what's worth doing:

![The Make gil page: tiles for crafting, gathering, map gathering, monster drops, retainer ventures, crafting leves, vendor buys, coffers, desynthesis, the Doman Enclave, treasure maps and stack splitting](images/make-gil.png)

### Choose what your retainers bring back

**Retainer ventures** suggests the best-paying venture for each retainer. They share out what your world buys in a day, so they
don't all bring back the same thing. Press **Use this**, and runs send that retainer on it from then on:

![The Retainer ventures page: a suggestion for each retainer with its gil and sales a day, two already in use, and the full list for one retainer below](images/ventures.png)

### Warnings before you spend gil

Make gil checks the last 30 days of sales and marks items to be careful with, such as a long gap in sales, only one or two
people buying, or a price well above the usual. The warnings show in gathering, ventures, vendor buys and currencies too. Open a row to see why:

![Crafting results with warnings: above usual price, others ask too much, profit looks too good, expensive and slow, and a 12-day gap in sales that's opened to explain it](images/warnings.png)

### Every number, shown

Crafting counts each material at wherever it's cheapest: an NPC, your world, or another world when the trip saves enough.
Open a row to see what to buy where:

![Crafting results: profit, return, costs, sale price, sales a day and level for each recipe, with the best one open to show each material, its price and its world](images/crafting.png)

## What you need

Nothing, for runs at a summoning bell you've opened yourself. Optional:

- [vnavmesh](https://github.com/awgil/ffxiv_navmesh): walks to a bell or a market board
- Lifestream: teleports, the inn room, and world travel for GC seals
- Gather & Chill: gathers timeworn maps for Make gil
- [Market Board](https://github.com/fmauNeko/MarketBoardPlugin): click an item on Make gil to see its listings and sale history
- AutoRetainer: Autopilot can start right after it's done
- AetherDuty: pauses between duties so the GC seals queue can be bought, and can start a run between duties

## Install

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this link into the empty box:
   ```
   https://raw.githubusercontent.com/Seruthei/AetherPlugins/main/repo.json
   ```
3. Click **+**, then **Save and Close**.
4. Type `/xlplugins`, search for **AetherMarket** and click **Install**.
5. Open it with `/am`, or just open a summoning bell.

That one link also lists [AetherTweaks](https://github.com/Seruthei/AetherTweaks) (quality-of-life tweaks) and
[AetherDuty](https://github.com/Seruthei/AetherDuty) (runs duties on a loop), so you only need it once. If you added AetherMarket's own link
before, you can remove it so nothing shows up twice.

Turn off any other undercut or selling plugin first, so they don't both act at the bell. If you use AetherTweaks, turn off
its Auto-Retry Compare Prices while AetherMarket runs.

## What it does

- **Sell:** what a run would list, take back and sell to the NPC, with what each item is worth and about what it would be
  listed at. Sell now, Undercut now, or only the retainers that need it.
- **New listings are guarded too:** bait listings are left out, and a lot stays in your bags when it would go far under what
  the item usually sells for.
- **Sell rules:** per item a floor, ceiling or fixed price, lot size, how many to keep, how many listings up, NQ or HQ, and a
  preferred retainer. Category rules, a never-sell list, and import or export as text.
- **Undercutting:** reads the live listings and recent sales and goes just under the cheapest other seller. With **Raise when
  cheapest** on, a price well under the next seller goes up to just below it.
- **Guards:** step limit, floor from recent sales, bait filter and raise limit. Anything that trips one waits on the Flags page.
- **Undercuts without a run:** Universalis and the market board pages you open show what's been undercut since your last run.
- **Take back slow sellers:** listings that sat under your floor too long come back to your bags.
- **NPC selling:** junk from a list you choose, or anything worth less than a set amount, goes to the retainer's shop.
- **Protected items:** crafted items, items in your gear sets and gear worth many seals can be kept out of selling.
- **Ventures:** collects them and sends every retainer out again during a run, on a Quick Exploration or a venture you
  pick for it. Suggestions are shared out, so your retainers don't all bring back the same slow seller.
- **Sales:** every sale your retainers made, per item, retainer and character, the last 30 days as a chart, and CSV export.
- **Slow sellers:** listings that have sat for days, and items that get undercut after every reprice.
- **GC seals:** green and blue gear on the market that's cheap for the seals it turns in for, grouped by world, with a buy queue.
- **Make gil:** crafting, gathering, vendor buys, currencies, retainer ventures, maps and stack splitting, priced for your world.
  Warns you about items with long gaps between sales or a price well above usual.
- **Autopilot:** starts a run by itself every 1, 2 or 4 hours once you've stood still, or right after AutoRetainer finishes.
- **Safety:** stops and warns you when a Game Master is nearby or talks to you, holds runs while you type, and can add random
  pauses.
- **When you're away:** can post to a Discord webhook of your own when something sells, when a run needs you, or when a Game
  Master shows up.

## Something went wrong?

Open **Report a problem** in the sidebar, or type `/am report`. Say what happened and press **Copy report**, then paste it
wherever you want to send it. Two more buttons also open #market-discussion on the Aether Plugins Discord or a new GitHub post.
The report leaves out your characters' and retainers' names, your home world, your Windows user name and what you typed into
settings. The page shows everything that's copied before you send it.

## Commands

| Command | What it does |
|---|---|
| `/am` or `/aethermarket` | Opens the window |
| `/am run` | Runs every retainer |
| `/am sell` | Lists and sells to the NPC without repricing |
| `/am read` | Looks at everything and changes nothing |
| `/am undercuts` | Re-checks what's been undercut |
| `/am ventures` | Only collects and sends ventures |
| `/am history` | Only reads each retainer's sale history |
| `/am maps` | Opens map gathering in Make gil ([AetherTweaks](https://github.com/Seruthei/AetherTweaks)' Timers open it when you click the map allowance) |
| `/am autopilot` | Turns Autopilot on or off |
| `/am pause` | Pauses or resumes a run |
| `/am report` | Reports a problem |
| `/am stop` | Stops right away |

## Universalis

AetherMarket asks [Universalis](https://universalis.app) for prices. It sends only world, data center or region names and item
IDs, nothing about you.

## Make it yours

Open **Settings** and find **Appearance**.

- **Looks**: Aether, Abyss, Ember, Grove, Sakura or Graphite. One click changes every color in the window.
- **Glass**: a solid window, glass the game shows through, or blurred glass that softens the game behind it so text stays easy to read.
- **Living header**: the top of the window shows what's happening. Light drifts while nothing is going on, streams during a run, bursts when the run finishes and turns red if something went wrong. Turn it off if you'd rather it held still.

The magnifying glass at the top of the window finds any page or setting as you type, and can start, pause or stop a run.

Every list sorts when you click a heading, and a right-click on the headings picks the columns you see.

## Build it yourself (Windows)

1. Install the **.NET 10 SDK** (x64) and launch the game with Dalamud (XIVLauncher) at least once.
2. In the inner `AetherMarket` folder (the one with `AetherMarket.csproj`), run:
   ```
   dotnet build -c Debug
   ```
3. In game, add the full path to `AetherMarket\bin\Debug\AetherMarket.dll` under `/xlsettings` > **Experimental** >
   **Dev Plugin Locations**. Turn off the installed version first, so you don't run both.

## Support

AetherMarket is free and every feature stays free. If you'd like to say thanks, you can leave a tip on
[Buy Me a Coffee](https://buymeacoffee.com/seruthei) or support it monthly on
[Patreon](https://www.patreon.com/seruthei).

Several selling features were inspired by [AutoSeller](https://gitlab.com/grindless/ffxiv-autoseller). No AutoSeller code is
used.

This is an unofficial fan project, not affiliated with or endorsed by Square Enix.

## License

MIT; see [LICENSE](LICENSE).
