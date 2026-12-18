---
name: review-test-session
description: How to review a Live Traffic Routing test session from the game's logs and the ModsData CSV files (captures, hotspots, bottlenecks, links), and how to plan A/B runs. Use when the user asks how a run looks, to analyse results, to look for gaps or odd numbers, or to plan the next test.
---

# Reviewing a test session

## Where the data is

`%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\`
- `Logs/LiveTrafficRouting.log` (this session) and `Logs/LiveTrafficRouting-prev.log` (the previous one: the game
  rewrites log files on every start, so read the log **before** the user restarts, or use -prev).
- `Logs/Modding.log`, `Player.log`, `Player-prev.log` for exceptions from the game.
- `ModsData/LiveTrafficRouting/`: `captures.csv` (one row per game hour, columns by name), `hotspots.csv`,
  `bottlenecks.csv`, `links.csv`, `cargo.csv` (one row per cargo station and game hour) (append-only; a header change renames the old file to `.old.csv`),
  `overlay-style.txt`, `overlay-preview.json`, backups (`*-backup-*.csv`, 5 kept).

Write analysis scripts to the scratchpad as files (heredocs with quotes break), read CSVs with `csv.DictReader`
(`encoding='utf-8-sig'`), group by `run_id`, and treat `-1` / empty as "not measured".

## What to check, every time

1. Errors: grep the mod log and Player logs for exception / error / warn / "could not".
2. Runs: settings, hours, game time span, and whether runs of different settings start from the same save time.
3. Per run averages of the key metrics, and the first game hour separately (differences already in hour 1 can't come
   from routing getting better over time).
4. **Does it add up?** Cross-check metrics against each other: e.g. fewer cars on the road must match faster trips
   (Little's law: cars = trips x trip time); if not, look for people changing travel mode, trips not happening, or a
   counting bug. Flat columns (always 0 or one value) usually mean a broken metric.
5. The detailed log's extra lines: speed-limit breakdown (local-street rule), "Cars removed by the game ... by road",
   bottleneck hours and the ongoing ranking.
6. Bottlenecks: is the #1 place stable, is its cause a real one ("slow traffic" = nothing matched: something we don't
   detect yet), do fix ideas make sense, do removal places match the bottlenecks.

## Run diagnostics (runs.csv, diagnostics.csv, "Run fingerprint" / "Diagnostics" log lines)

Check first, every time: the **fingerprint** of each run compared (game version, mods, start game time, road network,
population). A "differs from the previous run" warning means the runs are not comparable as a pair. `diagnostics.csv`
(one row per game hour, columns by name, `RunId` joins it with `captures.csv`): finished trips by kind
(`<Kind>Trips/TripMin/TripKm/TripQueuedPct`), personal cars by class (`CarCity…`, `CarToOutside…`,
`CarOutsideTraffic…`) and by purpose (`CarCityCommute…` etc.), trucks by class; vehicle mix (`<Kind>OnRoadAvg`,
`QueuedPct`, `SpeedPct`, `WaitingRouteAvg`); accidents; `FailedRemoved*` by reason; the game's city statistics; leisure
(`LeisureVisits*`, `LeisureBy*`); warehouses and `*InputEmpty` companies. Finished-trip times are **censored**: only trips that started after watching can end, so the average rises
for as many hours as the longest trips last (Barrier Island: car trips 44 -> 112 min over the first 3 hours). Use the
trips still under way (`<Kind>OpenTrips`, `OpenAgeMin`, `Open60Plus`, `Open120Plus`, `OpenStartUnseen`): finished
times are settled once `OpenStartUnseen` is near 0 and the open ages stop growing. `CarOnRoadAvg` ~ `CarOpenTrips`.
People by purpose (all modes): `People<Group>Travelling` / `There`, `PeopleWantingLeisure`. `ParkDistrict*` columns
count park-district visitors only.
Origin (driver's household; arrivals, commuters and tourists come in from the map edge): `Car<Origin>OnRoadAvg`,
`Car<Origin>Trips…`, `Car<Origin>OpenTrips/OpenAgeMin/Open120Plus`, `PeopleTravelling<Origin>`, `PeopleArrivingGoingHome`,
with origins Resident, Arriving (spawned at an outside connection, not yet moved in), MovingAway, Commuter, Tourist,
NoHousehold. A growing city adds arrivals all run long, so compare runs hour by hour at the same game time and check
that `CarArrivingOnRoadAvg` and `Population` track between them before blaming the mode for a difference.

## Warehouse report (warehouses.csv, 1.4.0+)

One row per warehouse and game hour (Statistics panel on; measurement only, warehouses are never priced). Match
warehouses across runs by X/Z (ids change between loads). Trucks heading there by kind (transfer in, pick-up, buying,
other), gate queue, learned intake, expected wait, fill, and transfer choices: into it / picked up from it (chosen by
other storages), sent out / received (chosen by itself). The 2026-12-14 test city: 0 transfers chosen into warehouses,
they pull goods themselves (decisions.md "Warehouse sharing, prove-it").

## Cargo report (cargo.csv, "Cargo" log lines)

One row per cargo station and game hour (70 columns, read by name). Questions it answers: who takes the trucks
(`TruckSharePct`, split export / buying / transfer), why stations close (`TripsWaiting*`, backlog by purpose, own
trucks out / stopped / round-trip minutes), whether exporters pick the nearest open station (`PickedNearestOpenPct`,
`ExtraKmVsNearestOpen`), the scale of the export choice (`ChoiceCostAvg` vs `EstFullnessTerm` / `EstSellTerm`, loads),
and planner vs reality (`ActualMinPerPlannedUnit`). First hour after load is skipped; trips that started before
watching are not timed, so the first 2-4 game hours undercount arrivals. Script: within one run group by `StationId`, never by name; **across runs match by `X`,`Z`** (ids change on every load). Older column sets are kept as `cargo-<time>.old.csv`; transfer
routes are in the log ("Cargo transfers ... top routes").
Truck sharing (2026-12-05+): `Sharing*` columns. `SharingTermAvg/TermMin` against `SharingExtraCostAvg` tell whether
the extra cost reaches the export search (term near 0 while the extra cost is high = it does not); `SharingSpillPct`,
`SharingWaitingOnHighwayAvg`, `SharingOthersBlockedAvg`, `SharingLongStoppedAvg` show when the queue blocks others
(that puts the station at the cap). Proof of effect: `NewExports` to a capped station fall against plain Eager at the
same game hours. Log: "Cargo sharing check", "...'s queue blocks others".

Priced by load size (2026-12-16+, last columns): `PricedUnderHalfPct` should be near 0 at stations near the cap (else small
loads slip through); `PricedFarOverPct` and the "elsewhere" count in the "Cargo hour" log line show overpricing.

Is the extra cost really in place (2026-12-17+): `SharingHeldPct` (all goods, so use this one). `Priced*` and `Slip*` only
cover exports that chose the station; those that pay mostly go elsewhere, so a low `PricedPaidAvg` alone proves nothing.

Jam rule and where skipped exports go (1.4.1+): `SharingSteerableWaitingAvg` = export/transfer trucks waiting to get in (the
only ones the jam rule counts); `SharingSpillPct` vs `SharingSpillOldRulePct` shows what the change did per station. The
`City*` columns are the whole city's exports this hour (same on every row of that hour: read one row per hour):
to stations / elsewhere / failed, and elsewhere split into `CityElsewhereOutside` (map edge) and `CityElsewhereWarehouse`
with their km. Before 1.4.1 this was only in the log's "Cargo hour" line. A station stuck at the cap for many hours with
few export trucks on their way and falling `SharingIntakePerHour` is the 1.4.0 lock-out (szczky, 2026-12-18).

Station queue price (2026-12-05 to 12-06, removed: it lowered intake; old runs only): `Lot*` columns (`LotLanes`, `LotMeters`, `LotPricedPct`, `LotPressureAvg`,
`LotMaxExtraCostAvg`, `LotEntries`, `LotAllLanes`). Since 2026-12-06 only the first 200 m after each entry from a public
road are priced (`LotLanes`/`LotMeters` = priced lanes); `LotMaxExtraCostAvg` is what an arriving truck sees; a few
units = too weak; `LotEntries` 0 = no price possible there. Trip limit drops: `TripLimitDropTrips`,
`TripLimitDropStockMax` vs `TripLimitSpace` (= the return cap: the station's send-out level; returning up to full space was tried 2026-12-06 and reverted).
Proof of effect needs all truck kinds: `HeadingBuyingAvg` and `HeadingTransferAvg` must fall, not only `NewExports`.
"Where is the queue" check: a station's own gate (`QueuedAtGateAvg`) vs the last 2 km (`QueuedOnAccessAvg`), and the
bottleneck report's "By street" for that jam counted in both directions (to the station + from Cargo Transfer
Station); counting only "to" under-states the station's part (2026-12-05 mistake).

## Known pitfalls (from earlier sessions)

- Rows about places or buildings must carry an id (entity index:version) and a position: names repeat (six stations
  were all "Cargo Transfer Station"). `cargo.csv` has `StationId`, `District`, `X`, `Z`; the log lists every cargo
  station with its id at load.
- Run-to-run noise is large; one run per setting can't show differences under ~10%. Prefer the Compare tab's
  "same game time" view and the significance badge.
- The route planner also picks the travel mode: a stronger congestion cost makes people walk instead of drive. Always
  compare car share of travellers and people walking, not only queues.
- Bicycles are personal cars in the game; group ("master") lanes are not real lanes; speed limits are stored at ~2x
  the shown value. See CLAUDE.md "Game data gotchas".
- Results recorded before a metric fix are not comparable with after (see `docs/decisions.md`).

## Reporting

Lead with what matters (a finding that changes conclusions first), with the numbers that show it. Separate "broken
metric" from "real effect" from "worth a look". Say plainly when an earlier explanation was wrong. Record lasting
findings in `docs/decisions.md` (choices, results) or `docs/research.md` (how the game works), and update its
"Open / next" list.

## Planning A/B runs

Same save, same game speed, ~49 game hours per setting (Native, Balanced, Eager), statistics panel and detailed log on.
Never change the save itself; use a copy for network changes. The game must be closed for deploys.
