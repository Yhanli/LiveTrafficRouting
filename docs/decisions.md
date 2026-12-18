# Decision log

What we chose to build (or not), why, and what changed our view. One place for decisions from all versions; add to it
whenever a design decision is made or a test changes our understanding, and keep "Open / next" current.

**Where things live**
- `README.md`: what the mod does, settings, panel metrics (for players and contributors).
- `CLAUDE.md`: how to work on the repo (layout, build, preview, UI gotchas, git, publishing).
- `docs/research.md`: how the game works (decompiled code, data we read), and how each system is implemented.
- `docs/decisions.md` (this file): the choices and the reasons, by topic, with the version or date they were made.
- `LiveTrafficRouting/Properties/PublishConfiguration.xml`: mod page text and changelog.
- `docs/releases/`: release notes drafts and the checklist before publishing.
- `.claude/skills/`: how we build the panel and overlay, and how we review a test session (read by Claude).

## Routing cost and presets

- **Congestion goes into travel time, not speed** (v1.0). Mixing the live speed with the usual speed capped a standing
  jam at about 4x slower (1/(1 - live share)), so jams barely changed routes. Mixing travel times lets a jam cost what
  it really costs. Details in research.md section 5A.
- **Replace vanilla's flow system instead of running alongside it** (v1.0): vanilla rewrites `FlowOffset` whenever its
  value differs, so two writers would fight. Our system keeps everything vanilla did (info view, city stats).
- **Penalty range: strength up to 1000%, cap up to 100x** (v1.0). At 300%, Eager still felt too weak in game; the A/B
  tests then showed the extra range is used (Eager = max).
- **Preset values come from A/B tests** on one 100k save against Native (v1.0): old Balanced had little effect (became
  Relaxed); old Eager gave queued -28%, speed +3%, jam warnings -87%, local streets +10% (became Balanced); max gave
  queued -38%, speed +6%, local streets +33% (became Eager). `ReapplyPickedPreset()` moves players to new values.
  Local-street numbers here predate the speed-limit fix (see Measurement), so they were measured on almost no roads.
- **A forecast of planned traffic instead of lane occupancy** (v1.1): an avoided lane gets no speed samples and resets
  to free flow, so every driver flees to the same detour until it jams too. Planned demand sees the herd coming.
- **Not built: alternative destinations** (v1.0). Trip purposes of queued cars: 78% going home, 14% commuting, 0%
  leisure or shopping, so almost no one in a queue could switch destination. Destination metrics stay in the panel.
- **The mod only helps where another route exists** (v1.0): a cargo yard with every truck at one entrance was a road
  network problem (no east-west link), and the mod page says so. That case led to the bottleneck finder (v1.1).

## Re-routing

- **Who re-routes:** cars, delivery trucks and taxis (v1.0); emergency vehicles on a run, with their own budget (v1.1).
  Public transport keeps its lines (fixed stops, and it ignores flow anyway). Garbage, post, hearse and maintenance
  vehicles are not covered (routes through several stops).
- **Re-route budget follows the route planner** (v1.1): 8-128 per run from how many new paths come back within one run.
  It stayed at 128 in the 2026-11 tests, so the planner is not overloaded.
- **Wait for a junction with a real choice** (v1.1: first for "route got worse", then also for "standing jam" after the
  2026-11-26 test), and
  never re-route inside a junction or first in line at it. A car in a jam with no choice ahead can't use a new route;
  in the first test half of the jam re-routes found nothing faster. After the change: ~80% of re-routes still come
  from the jam rule, ~52% of those find a faster route. **This rule is where tuning pays off next.**

## Measurement and statistics

- **CSV files, read by column name** (v1.0). Rejected SQLite (a native library to ship and keep working with the game's
  runtime) and storing in the save (principle: nothing in the save, so the mod can be removed any time). Players choose
  how long to keep statistics (1 game month to unlimited; 10 years and unlimited show a warning); the newest Native run
  per city and pinned runs are never trimmed. Nothing is recorded while the panel is off.
- **A run = mode + full settings** (v1.0); a settings change starts a new run and the partial hour is dropped, so runs
  compare like with like. The significance check (paired / Welch t-test) shrinks the sample size for lag-1
  autocorrelation, because neighbouring game hours are alike: plain t-tests called noise "real".
- **Cost baseline** (v1.0, 100k city, game speed 4): simulation speed -0.0%, FPS -0.4%, the mod about 1% of one CPU
  core and about 5 MB. Game memory from Unity's `Profiler.GetTotalReservedMemoryLong` (the process API returns 0 in the
  game's runtime). In the 2026-11 tests: Balanced ~5 ms per run (~2% of a core), Eager ~10 ms (~3.4%).
- **Performance review before 1.1** (2026-11-27). Routing runs for everyone; everything else only with the statistics
  panel on. Measured: mod 0.8-3.4% of one core, simulation speed within noise of Native (Eager about -2%), bottleneck
  finder 0.8-2.8 ms per sample (every 1024 frames). Changed: the queue walk remembers each car's head, so a sample walks
  every queue once (was once per queued car, up to cars x 256 steps in gridlock); the overlay rebuilds its shapes only
  on a change of view, style or zoom (3%+), or every 0.5 s, not every frame. Watch: the panel's history JSON (up to
  1,440 game hours, roughly 2 MB) is rebuilt and sent to the UI once per game hour while statistics are on.
- **Travel mode: count everyone on the move** (2026-11-27). Eager had 30% fewer cars than Native already in the first
  game hour, while people on public transport and shopping trips stayed flat; faster trips explain ~10%, not 30-50%.
  The route planner also picks the travel mode (research.md section 9), so higher car-lane costs make people leave the
  car. Added: car share of travellers, people walking, cycling, waiting for public transport or a taxi, waiting for a
  route. Panel notes no longer say fewer cars = faster trips.
- **Bicycles are not cars** (2026-11-27): the game builds them as personal cars, so every car query excludes them and
  their riders are counted apart. Passenger and despawn counts in earlier test builds included cyclists.
- **Local streets = shown limit 50 km/h or less = stored 100 km/h** (2026-11-27). Speed limits are stored at about
  twice the shown value; the cutoff was 13.9 m/s, so "On local streets" was ~1% and **"Keep out of neighbourhoods"
  never fired in any test** (v1.1 included). It is now 27.8 m/s. The neighbourhood penalty is untested and untuned.
  The hourly speed-limit breakdown in the detailed log stays as a check.
- **Despawns: count them, and where** (2026-11-26/27): per hour (stuck / no route / done) and per place; lots and paths
  only as a total. The worst removal places were not the #1 bottleneck, so check both.
- **Neutral metrics** (2026-11-26): Local streets and Public transport share are not coloured good or bad, each with a
  note. More spreading isn't automatically better or worse.
- **Keep the previous log** (2026-11-27): the game rewrites log files on start, which lost a whole test session once.
  The mod copies it to `Logs/LiveTrafficRouting-prev.log` before logging starts.

## How we test

- **A/B on one save, one run per setting, ~49 game hours each** (2026-11-26): Native, then Balanced, then Eager, compare
  in the panel (Compare, "same game time"). The detailed log and the CSVs record everything per game hour, so one
  session tests several features. Results of the first round (save "Testing v1.1-1.2"): Balanced vs Native jam warnings
  -64%, queued -19%, speed +8%; Eager queued 7.3% vs 10.4%, stuck despawns 16 vs 31 per hour.
  - **Caveats found later:** run-to-run noise is large (public transport share 18-27% across four Balanced runs), so
    single-run differences under ~10% aren't conclusive; part of the gain was people leaving the car; and the
    neighbourhood rule was off. **Re-run Native / Balanced / Eager with the current build.**
- **Look at the UI without the game** (2026-11-26): panel and overlay previews (see CLAUDE.md, "Previews without the
  game"). The real check is still in game.
- **Saves are never changed by the mod**; tests that need a different road network use a copy of the save.

## Bottleneck finder (v1.1)

How it reads the game is in research.md section 8. The choices:

### What counts as the problem

- **The head of the queue, not where cars stand**: fix the start of a queue. Stop-and-go is one queue (the car ahead
  counts while under max(3 m/s, 40% of its limit)); before that, crawling queues broke into short chains with heads
  mid-street.
- **Road joints are not places**, and queues from several streets that end at one junction are one problem, named after
  the junction (ranking).
- **Ongoing ranking over 24 game hours, with thresholds** (2026-11-26): at least 5 stuck cars per hour on average, in at
  least a quarter of the hours. One-hour flashes and normal queuing don't show.
- **Status: cleared / getting better / getting worse** (2026-11-27). A fix used to stay listed for up to 24 hours.
  Cleared = no queue for 3 game hours (moved to the bottom, "fixed?"); better / worse = last 3 hours vs the average.

### Causes

- From the head's blocker: traffic lights, turning across oncoming traffic, cars crossing their path, cars entering
  from buildings; give way / stop sign, busy junction (3+ roads), parking.
- **People crossing** (2026-11-27), at a crosswalk or where there is none (jaywalking). Before, these queues showed as
  busy junction or slow traffic.
- **Lanes merge / cars merging onto the highway** (2026-11-27). Before, only two road pieces with different lane counts
  counted, so a 3-to-2 merge right before the Ashbourne junction showed as "slow traffic 90%" for days.
- **Buses or trams at a stop, service vehicles stopping in the lane** (2026-11-27).
- **"Slow traffic" means nothing else matched**: a high share points at something not detected yet, not an answer.

### Lanes and junction advice

- **Leave group ("master") lanes out of every lane count** (2026-11-27): the game adds one per group of lanes cars can
  change between, with all their turns, so it read as an extra lane ("3 lanes; lane 2 can turn left or go straight or
  make a U-turn" on a 2-lane approach where lane 2 can only go straight or U-turn). Routes that name a group lane map
  to its first real lane.
- **Count lanes where they reach the junction** (2026-11-27), not road lanes: a 2-lane approach (3 merging into 2) read
  "3 lanes, 2 can turn left, 3 can go straight". **List lanes from the left as the driver sees it**, with what each can
  do, so players can check them against the road. Left/right are always the driver's view; the queue line has arrows.
- Advice is a problem sentence, then "Try: ...", at most 4 per place; specific advice replaces the general one for its
  cause. Rules: few lanes for the main turn; one lane holds most of the queue; turning is slow (per-lane throughput,
  turns vs straight; found when the Ashbourne queue cleared once both lanes could turn); lanes merge right before the
  junction; shared turn-and-straight lane blocked by cars turning across oncoming traffic; turn lane too short; the
  turn runs into fewer lanes after the junction, or the next road loses a lane within 200 m; the queue reaches back
  into the previous junction (how gridlock starts); mostly trucks (50%+), naming where they come from.
- Per-hour turn counts are small (10-50 per lane in a jam): a game hour is only ~3 minutes of driving.

### Fix ideas (new roads, missing turns, turn-arounds)

- **A fix must let drivers skip a listed bottleneck** (2026-11-27). Before, any queued car's detour anywhere on its route
  counted, and ideas stayed listed with every bottleneck cleared (a winding cargo-yard road was suggested). Now the long
  way round must pass within 80 m of the head of the driver's own queue; each idea belongs to its bottleneck, shows in
  that place's details under "What you can do", and goes when the place is cleared or off the list.
- Detours: two route points <= 400 m apart that the route takes >= 1 km and 3x to connect; at least 10 drivers per hour;
  seen in a quarter of the window; merged within 200 m; at most 2 per place.
- Turn-around only when the route comes back the opposite way on the same street and uses no highway (a highway loop
  ramp also faces back). Missing turn when the ends are within 3 road pieces; otherwise a new road (ramp if it meets a
  highway). Same street at both ends reads "shortcut across a bend of X". "A to B" and "B to A" are one idea.

### Where drivers come from and go to

- **Areas of about 1 km, not single streets** (v1.2, 2026-11-28). Per street, one neighbourhood split into many small
  entries and only the top 3 showed; street middles made poor map points; "outside the city" was one lump with no
  position; the ongoing view showed only the latest hour. Now trips are counted on a 250 m grid with the named place
  found there, grouped at the end of the hour (busiest cell first, cells within 500 m join it), and named: a building
  or lot with half the area keeps its name (cargo stations matter), a district with 60%, else "around <top street>
  (N streets)"; outside the city per map side. Top 4 with 5%+, the label says how much they cover, the tooltip lists
  the streets inside (the user asked to keep them visible), and the ongoing view adds up the whole window. The
  hourly log prints the old by-street lists next to the areas for comparison.

## Map overlay

- **Long coming-from / going-to arcs** (2026-11-26, user preference): they show clearly where traffic comes from and
  goes to. Short direction stubs were tried and dropped. Arcs end at the ring, at the ring's height.
- **The ring marks where the queue enters the junction**, not the junction's centre point (far from the problem on a
  wide junction) (2026-11-27).
- **Only the turns the queue uses**, within 120 m of the ring; unused turns made busy junctions unreadable.
- **Widths follow the camera** (2026-11-27): thinner up close (down to 12%), wider far out (up to 12x) so lines keep
  their size on screen.
- **Outlines in two passes** (all outlines, then all fills): piece by piece, every joint of a route showed a dark dot.
  Lines along a lane are hidden where cars and labels sit on them (the overlay is painted on the road); accepted.
- **Style file** `ModsData/LiveTrafficRouting/overlay-style.txt`, re-read while the game runs. Changing defaults bumps
  `kStyleVersion`, which replaces the player's file once (the old one is kept as `overlay-style.old.txt`).
- **Clicking a name moves the camera, it doesn't select**: selecting made the pin hop between a road's label positions.

## Panel wording

- Plain words; **"What we see"** (observations, problems in yellow) separate from **"What you can do"** (bullets).
  Testers couldn't tell an observation from a recommendation.
- Every street or place name in the details is a clickable chip; a colour legend matches the map.

- **Panel placement and Esc** (2026-12-02): draggable by the title (own drag, position saved in settings; the game's
  draggable panel moves with content height), Esc closes the panel and clears the map selection and roadworks tool
  unless pinned (pinned: Esc only clears). Details in the `panel-and-overlay-ui` skill. Checked in game (2026-12-02):
  drag, pin and Esc work, and Esc does not open the pause menu.

## Publishing and feedback

- **Feedback goes to GitHub issues** (v1.0). Paradox Mods only accepts a Paradox forum address as ForumLink; GitHub is an
  `ExternalLink`.
- **The mod page says "navigation app"**, never the trademarked name; `tools/check.ps1` enforces it.
- **Publish and commit only when asked**: both act under the user's own accounts.
- **Paradox Mods limits, learned by failed uploads** (1.1.0, 2026-11-27): at most 10 screenshots, each .jpg / .jpeg /
  .png with a name of 128 characters or less, each image under 2.1 MB (all checked by `tools\check.ps1`). The upload
  signs in through Steam (the Paradox account linked to the Steam account on this PC, not the game's sign-in) and is
  refused while that account's email is not verified: check the email in the Paradox account settings before a
  release. Adding screenshots means dropping others (1.1 dropped Runs and Options for the two Causes shots).
- **Everything after 1.0.0 is one release, 1.1.0** (2026-11-27): the planned 1.2 (bottleneck finder) was folded into
  1.1, since none of it was published. Draft and checklist: `docs/releases/v1.1.0.md`.

## Cargo stations (2026-12-02)

- **Measure before changing routing.** One cargo station takes most trucks while others sit idle (train, harbour and
  airport alike). The code reading (research.md section 10) points at the export choice: distance wins, the only balancing is the 10-trip on/off limit, and the learned cost counts distance, not time. Before any
  fix we built the **Cargo report** (`CargoReportSystem`, statistics only): per station and game hour in
  `cargo.csv` + one log line per hour (per-station lines with the detailed log). It also logs once how many stations
  rent a property. **Result (2026-12-02): all 8 do**, so fullness is counted (up to 2000); the first reading, that it
  was ignored, was wrong. Open: how 2000 compares with the route cost (FullPct vs TruckSharePct).
- Trucks are sampled every 256 frames (about 1.4 game minutes); trip time is from the first sample a truck is seen
  heading to the station to its arrival, plus one interval. Trucks already on their way when watching starts don't
  count towards trip time. "Queued at gate" = within 400 m of the station and under 1 m/s. "Sent elsewhere" = a truck
  whose target changed from this station to another.
- **Every per-entity row needs an id and a place** (2026-12-02): the first version named stations only, and six were
  all "Cargo Transfer Station", so rows could not be matched to the map. Now: `StationId` (index:version, as in the
  bottleneck log), `District`, `X`/`Z`, and a list of all stations with ids at load. Also the trucks heading there split
  into export / buying (pick-up) / transfer, and the usable vehicles as the game counts them (max x efficiency).
- **First run (Eager, 9 game hours, 8 stations):** 5 stations were closed to exports almost all the time (own trip
  backlog 55 to 1650, every vehicle out), so 3 stations took ~93% of trucks. Trips took 135-250 game minutes for 2-5 km.
  The 10-trip switch, driven by the stations' own truck backlog, decides where exports go, not fullness or the learned
  cost (closed stations had the lowest sell cost).
- **Second run (Eager, 17 game hours, same save):** efficiency 105-106% everywhere, so staffing is not the cause;
  stations have 16 trucks (harbour 24, airports 8) and their own trips take hours. The harbour closed at 06:00 too,
  leaving 2 of 7 stations open; 264984:1 took up to 48% of trucks. Backlogs of 264986:1 and 264985:1 keep growing.
- **Correction (2026-12-02, report v3 at load):** the closed stations' backlogs are almost all **storage transfers**
  (264986:1: 1519 of 1604; 264985:1: 206 of 206; 264983:1: 112 of 113; airport 12 of 12), not deliveries to companies
  as said before. Transfers between storages fill the station's own trucks and trip the 10-trip limit. Next: where the
  transfers go and why so many (the transfer choice in `SetupStorageTransferJob` has only a 0.0001 per-request penalty).
- **Lever for the fix (2026-12-02):** the export choice is Burst-compiled (no Harmony), but a station's learned
  `TradeCost.m_SellCost` is read only by the station choices (export, storage transfer, post) and the debug views, so
  the mod can add a load penalty there. It cannot reopen a closed station: the 10-trip switch counts the station's own
  delivery backlog. To size the penalty we need truck loads and the route cost scale.
- **Report v3 (one pass, 70 columns):** export / buying loads; planned route (truck `PathInformation`: km, duration)
  vs actual trip; for each new export whether it picked the nearest open station that takes its resource (+km, or a
  closed one); the route planner's export choices (exporter `PathInformation`: destination, total cost, km; failed /
  elsewhere city-wide); the station's own trucks (out by purpose, returning, not on road, stopped, dispatched, out-leg
  and round-trip minutes and km); backlog by purpose with start / end of hour; estimated fullness and sell-cost terms.
  `PathInformation.m_Duration` units are the planner's own; compare `ActualMinPerPlannedUnit` between stations, not as
  minutes.
- **Export choice is route cost only (Eager v3 run, 2026-12-02):** the station term is clamped at 0 for any station
  with free space (fullness term -935 to -1630 vs sell term 8 to 22), so the load penalty must be big enough to beat
  2000 x free share (about +40 sell cost per unit at half full and loads of ~2500) before it changes anything. The
  Native v4 run gives the route cost scale to set it.
- **Native v4 run (2026-12-02, 380 game hours, 51,769 export choices) vs Eager v3 (same 24 game hours, matched by X/Z):**
  live routing does not fix cargo: export trip 194 (Native) vs 190 min (Eager), 15 vs 15 trucks at gates, 4.0 vs 4.4
  stations closed; Eager only moved trucks between the open stations (top share up to 67% vs 44%). One run each.
  Over 16 Native game days the top station's share grows from ~41% to ~63% (station at 384,-4089).
  Export choice scale: total route cost median 25.6 (p10 22.5, p90 32.5), 6.2 km, about 4.6 per km; loads ~2,770;
  station term clamped at 0 (fullness -1,211 avg vs sell +13). So a balancing penalty must first cancel the fullness
  term exactly (per station and resource, from free share), then add a load cost in route units (a few km's worth).
  Closed stations' backlogs are transfers they started (e.g. 1946,278: 2,500 waiting, 5,238 transfer choices, 29% road
  only); their own trucks need 100-200 min for an out leg of 0.4-3 km, so check in game where those trucks drive.
  Planned vs actual trip is ~0.3 min per planned unit at every station: the delay is city-wide, not one station's.
- **Cargo balancing option (built 2026-12-02, off by default, only with the mod on):** exact cancelling of the
  fullness term per station was dropped: the station term depends on each exporter's load (about one truckload,
  varies by resource and truck size), so one sell cost can't give the same penalty to every load, and raising it on
  all stations would also push storage transfers away from cargo stations. Instead `CargoBalancingSystem` **pauses
  exports to a station with a jammed gate**: 10+ stopped trucks within 400 m -> sell cost 300 for its stored resources
  (station term >= ~1,000 for loads of 1,000+, vs route costs ~25), so new exports pick another open station; resume
  after >= 1 game hour when the gate queue is <= 4 and export trucks heading there <= 1.2x the other open stations'
  average. At most half the open stations paused. Originals are put back before every save (`PreSerialize`, autosaves
  too), when the option goes off and on unload. Transfers into a paused station stop too (wanted). Logged on every
  pause / resume; `cargo.csv` has `BalancingPausedPct`; the run label gets " + cargo balancing".
- **Cargo balancing v2 (2026-12-02, after 4 game hours of v1):** a gate-queue trigger is too late: when the Harbour
  hit 10 at its gate, 198 export trucks were already on their way (2-3 game hour trips), so it jammed for hours anyway.
  A "more trucks on the way than the other stations" trigger was replayed on the recorded runs and dropped: the station
  at (-5399, 3811) has 150-200 on the way and never jams, while (384, -4089) jams at ~135, so it would pause the
  station that copes. v2 **learns each station's limit**: at the start of a jam (gate clear -> 10+, mostly exports),
  the export trucks on their way then; pause from 80% of the average limit, resume at 60% and a clear gate (>= 1 game
  hour). Jams without a learned limit still pause it. At least 2 stations that take exports stay unpaused. A replay
  of "lowest value during a jam" gave far too low limits (jams linger after the trucks on the way drop), hence "start
  of a jam". Pick-up trucks (companies collecting imports; up to half of a gate queue) are not affected by a pause;
  `cargo.csv` now splits the gate queue into exports and pick-ups (`QueuedAtGateExportAvg`, `QueuedAtGateBuyingAvg`).
- **Cargo balancing v2 result (2026-12-02, 22 game hours vs Native and Eager, same hours, matched by X/Z): worse.**
  Trucks at gates 22.7 (Native 16.2, Eager 14.0), export trip 215 min (193, 187), station-hours with 5+ at a gate 27
  (21, 21); exports delivered unchanged (~103/h). Why: (1) only 3 stations take exports (4-5 are closed by the game for
  their own transfer backlogs), so "keep 2 open" blocked most pre-emptive pauses, e.g. (384,-4089) reached 233 on the
  way with a learned limit of 231 and jammed for 5 game hours; (2) a resume releases pent-up choices: the Harbour went
  from 3 to 307 trucks on the way within ~3 game hours of resuming and then jammed 06:00-12:00. With total export
  demand above the gate capacity of 3 stations, pausing only moves the jam and adds bursts. Leave the option off; the
  lever is capacity: reopening the closed stations (their own trucks take 100-200 min for 0.4-3 km legs) or the gates.
- **Serpentine access roads (2026-12-02, user's screenshot):** a cargo station is reached only through a long
  back-and-forth road (a queue buffer). Every truck drives all of it; route cost grows with distance, so the game sees
  the station as far away and sends exports elsewhere. Data matches: planned route vs straight line 3.6x at
  (-5399, 3811) and 5.4x at (1946, 278), ~2x elsewhere. **Correction:** "(-5399, 3811) never jams" was wrong to
  conclude: the gate metric counts stopped trucks within 400 m, and a queue along such a road is mostly farther out.
  If the report is extended: count stopped trucks heading to a station anywhere on their last km(s) of route, not by
  distance from the building.
- **User test, loop removed at a busy station (2026-12-02 screenshot):** with a direct access road the same queue ran
  back onto Harborview Highway. The gate's intake rate is the limit; the loop is a useful buffer there, and its extra
  route cost also steers some exporters to other stations (a direct road makes the station look near and attracts
  more). Advice: keep loops at busy stations; shorten the closed stations' own truck trips instead. The bottleneck
  finder doesn't list a queue whose head is the station's own entrance (open item if we want it there).
- **Balancing v2 side effect, still visible after it was turned off (2026-12-02 21:15):** pause / resume cycles
  sent up to 384 trucks towards the Harbour (normally 150-200); its gate takes ~55-75 per game hour through one
  entrance lane on Strawberry Street (bottleneck finder: "1 lane reaches the junction ... 74 could go straight"), so
  export trips there reached 346 min and the backlog needs ~4 game hours to clear. ~80 of the trucks heading there are
  pick-ups. Lesson: on/off pausing of a station creates rushes; any future balancing must be gradual.
- **Cargo trip limit option (built 2026-12-02, off by default, only with the mod on):** `CargoTripLimitSystem`, every
  16 frames (the game's converter rate), keeps each cargo station's own trip queue at <= 7 (the game closes it to
  exports at 10) by removing the newest **storage-transfer** trips. Goods go back to the station's stock only up to the
  level where it starts sending goods out again (min(80% of the per-resource limit, 200,000)), so it doesn't start new
  transfers at once; the rest is dropped (as in the game's own queue clears) and logged. Export and other trips are
  kept: export trips are already paid and the goods already out of stock. Desk check on the recorded queues:
  (-5963,-619), (-3959,2336) and the International Airport are almost all transfers -> should reopen at once;
  (1946,278) keeps ~90 other trips, ~1 game day at its ~4 trips/hour. Columns: TripLimitRemovedTrips /
  ReturnedUnits / DroppedUnits; the first trim per station is logged. Run label " + cargo trip limit".
- **Cargo trip limit, first result (2026-12-02, run 20261202-214034, 8 game hours 18:00-01:00 vs Native and Eager,
  same save and hours, matched by X/Z):** closed stations 4.0 -> 0.5; stations with 10%+ of trucks 3.2 -> 4.8; top
  share 39% / 35% -> 27%; trucks at gates 11.9 / 17.0 -> 6.3; export trip 168 / 183 -> 151 min; **exports delivered
  93 / 95 -> 152 per game hour (+60%)**, all arrivals 142 -> 220. The earlier "throughput is capped at ~100/h" was the
  cap of 3 open stations: the closed stations were the bottleneck. New busiest: the International Airport (27-31%, ~210
  export trucks on the way, queue outside the 400 m gate measure). (-5399, 3811) now gets ~3 export trucks on the way
  (its long loop makes it look far). Cost: ~120 transfer trips/h trimmed at (1946, 278), ~50 at the airport; effect on
  warehouses not measured yet. Next report update: queue along each station's access road, station street names.
- **Gradual truck sharing option (built 2026-12-02, "Share trucks between cargo stations", off by default, mode 2 of
  `CargoBalancingSystem`; replaces the pause mode when both are on):** seen with the trip limit on: when one station
  stops taking exports, its nearest neighbour gets the whole flow (112 -> 228 export trucks on the way within a game
  hour). Target extra cost = 0.4 x (export trucks on the way - 1.2 x average of open stations that take exports),
  0..60 route units (~0-13 km), moved 30% toward the target every 256 frames, so it rises and eases gradually (no
  rush). Applied as the station's sell cost per resource: (cost + 2000 x free share) / (0.01 x usual export load of
  that resource), free share as the export choice computes it (whole storage limit); usual load learned from the
  exporting companies' amounts (slow average). Never below the game's own value; put back before saves. Side effect:
  transfers into a station with an extra cost drop. Replay on the trip-limit run: only the 1-2 overloaded stations get a
  cost (Airport +12 km at 245 on the way, (-3959, 2336) +13 km at 273), others ~0. Column `SharingExtraCostAvg`.
- **Trip limit + gradual sharing result (2026-12-02, run 20261202-220326 vs trip limit only 20261202-214034, Eager,
  Native; same save, same 10 game hours 18:00-03:00, matched by X/Z):** top station share 39.5 (Native) / 35.6
  (Eager) / 28.5 (limit) -> **20.7%**, peak 42 / 42 / 37 -> **24.5%**; most export trucks on their way to one station
  189 / 182 / 273 -> **150**; trucks at gates 13.4 / 14.8 / 5.3 -> 5.3; export trip 172 / 184 / 155 -> **145 min**;
  exports delivered 99 / 98 / 166 -> **167 per game hour**; trips trimmed 148 -> 132 per hour. Sharing keeps the
  airport and its neighbour from taking turns flooding; the trip limit does the capacity gain. The old pause option
  ("Spread trucks over cargo stations") was worse than nothing: candidate for removal before release.
  Open: effect of dropped goods on warehouses / industry; queue along access roads (400 m gate measure misses loops
  and airports); station street names in the report; Beech Street station needs a longer buffer (in game).
- **"Spread trucks over cargo stations" removed (2026-12-02, user's decision):** the on/off pause tested worse than no
  mod and would confuse players. Sharing moved to its own `CargoSharingSystem` (same safety: originals put back before
  saves, when off and on unload); report column `BalancingPausedPct` dropped. Saved settings with the old option are
  simply ignored.
- **Truck sharing v2: waiting time, a soft booking system (built 2026-12-02, user's idea of booking slots / arrival
  times):** replaces "0.4 per truck above 1.2x the average". Per station: arrival estimate per truck = straight-line km
  x the station's learned minutes per km (trucks stopped within 400 m arrive now; distance stays right when Eager
  re-routes); intake per game hour learned from arrivals in hours when the gate was busy (3+ waiting on average), else
  raised to what was seen; usual trip time learned from fresh trips. Queue played forward in 15-minute slots up to the
  usual trip time; extra cost = expected wait x 0.17 per minute (a minute waiting costs as a minute driving; Native run:
  ~28.5 cost for ~170-minute trips), cap 60, gradual (30% per check). Replay on the trip-limit run (trucks spread evenly
  over the trip time): the cost now goes to the slow station (384,-4089: intake ~30/h, ~150 on the way, waits 2.5-4 h,
  +27-41) instead of the busiest ones (airport 248 on the way at 66/h: ~33 min, +6; (-3959,2336) 309 at 80/h: ~1 h,
  +11). Limits: one cost per station (all factories see the same, priced at the usual trip time); departures from
  factories can't be timed. Columns: SharingExpectedWaitMin, SharingIntakePerHour, SharingMinPerKm.
- **Route choices need a 16-frame sampler (report v4):** the planner's result sits on the exporter / storage only until
  `ResourceExporterSystem` / `StorageTransferSystem` read it (every 16 frames), so the 256-frame report caught almost
  none ("export choices" was 0 most hours in the v3 Eager run). `CargoChoiceSystem` checks every frame (the 16-frame readers run at an offset the update system picks, so a 16-frame sampler could miss them all): export
  choices (cost, km, failed) and storage-transfer choices (by the station or with it as partner; partner kind; sending /
  receiving; road only vs rail / ship / air) plus the top transfer routes per hour in the log.
- **Old report files are kept** (cargo-<time>.old.csv) when the columns change; the old code deleted the previous
  `.old.csv`, which would have lost a run.
- Not in the panel yet: the CSV and log first; panel / Copy summary once we know which numbers matter.
- Planned fixes, in order, once the report gives the "before" numbers: (1) a smooth cost for station load (waiting
  trips, trucks heading there; fullness already counts), (2) count trucks already on the way, (3) learn from trip time,
  (4) check whether live traffic changes the choice at all (time weight is 0.01) and if not, price it into the target.

## Game update 1.7.0f1 (2026-12-03)

- Game went from 1.6.4f1 to 1.7.0f1 (~52 GB update). The mod (and Better Cursor Light) compile unchanged against it.
- Unchanged: `TrafficFlowSystem`, `PathfindQueueSystem`, `ModificationJobs`, all cargo choice / storage / transfer
  systems, `TradeCost`, the station closing rule. Changed, additive: car lanes can restrict vehicle types (truck bans),
  park paths, entry/exit access rules, leisure districts, pets; delivery trucks and cars now pass their vehicle type
  when re-planning (our re-routing marks routes obsolete and lets the game re-plan, so the bans apply). The cost
  formula's speed / FlowOffset part is unchanged. `TripNeededSystem` changes are citizen trips only.
- Of the 93 game types our jobs read, only `PathInformation` changed (new `m_TargetAvailability`). The published 1.2.0
  doesn't use it: players are not affected. Our working build (cargo report / choice capture) was rebuilt and
  redeployed against 1.7.0 on 2026-12-03 07:01; the 1.6.4 build would have read wrong memory there.
- Check used: list every type in `ComponentTypeHandle<>` / `ComponentLookup<>` / `Buffer*<>` / `NativeArray<>` in our
  code and diff their `public ... m_*;` fields between the two decompiled folders.
- Game UI: `InputActionConsumer` (Esc) and the `GameTopLeft` slot are still there.
- **Correction (2026-12-05, after reading the release notes and the behaviour diffs):** "citizen trips only" undersold
  it. 1.7.0 changes *how much people travel and where they go*, so every 1.6.4 result is a different game, and the
  Native baseline must be recorded again:
  - Leisure rework (`LeisureSystem`, `CitizenPathfindSetup`, `CitizenBehaviorSystem`, `ResidentAISystem`): people go
    out more often, and the venue is picked by a **pathfind target search** (route cost + penalties for wrong type,
    crowding, district). Our congestion cost now moves *where* people go for leisure, as well as route and travel mode.
    The game records the leisure travel method (walk / transit / car / bike) and has its own
    `CityLeisureStatisticsSystem` (visits, visitors, capacity by category).
  - Old saves convert each citizen's leisure counter on first load (`FormatTags.LeisureCounterRework`): the first
    game hours after loading a 1.6.4 save are a transition, not steady state.
  - Commercial demand fix and the death-wave fix: the city keeps changing during a run (population, shops), so a run
    needs city-size columns and same-hours pairing.
  - Personal cars and delivery trucks now plan with their vehicle type (`m_VehicleTypes`), so vehicle-restricted lanes
    apply to them. Restrictions come only from road prefabs (`CarLaneData.m_RestrictedCarTypes`, editor / custom
    assets). The car cost formula is unchanged, apart from park paths when `IgnoreParkPathCosts` is set.
  - Public transport: vehicles on lines with few vehicles no longer wait long at stops to even out spacing (affects
    the "bus at a stop" queue cause and transit share). Paid parking can now come from overlay (park) districts.
  - Route failures now say why: `PathInformation.m_TargetAvailability` (no start / no end targets).
  - Source: the patch notes via patched.gg (SteamDB and the wiki refused automated reads); no hotfix after 1.7.0f1
    found on 2026-12-05.

## Run diagnostics and the 1.7.0 baseline (2026-12-05)

- **Why:** the 1.6.4 baseline is void (see "Game update 1.7.0f1", correction), and each Native run costs the user
  hours, so the new baseline must answer questions beyond the current scope too (user: "think strategically").
  Everything below is statistics only and changes nothing in the game. One build, one deploy.
- **Run fingerprint** (`RunDiagnosticsSystem`, `runs.csv`, log "Run fingerprint"): game and mod version, active mods
  with versions, start game time, population / households / workers / tourists, road pieces, car lanes and km,
  buildings, cargo stations, lanes banning trucks / cars / any type (with streets), and which vehicle types head to
  cargo stations (settles "are cargo trucks `DeliveryTruck`?"). Compared with the city's previous run: a different
  game version, mod set, start time or network is logged as a warning. A Native baseline stays valid while its
  fingerprint matches.
- **Finished trips** (`diagnostics.csv`, one row per game hour): every road vehicle watched every 256 frames; a trip
  ends when the vehicle leaves the road (parks: the game removes `Moving`/`CarCurrentLane`), or for non-personal
  vehicles when the target changes (bus stop to stop, next service job). Count, minutes, straight-line km and share
  of samples queued, by vehicle kind (15), personal cars by city / to outside / outside traffic and by purpose, delivery
  trucks by class. Trips under way when watching starts are left out (first hours undercount long trips). This is the
  "do trips get faster?" check the snapshot metrics never had (Little's law: cars on road = trips x minutes).
- **Vehicle mix** per kind: on road, queued %, speed %, waiting for a route (`PathFlags.Pending`), in an accident.
  Baseline for re-routing service vehicles later.
- **Accidents:** open accident sites (avg) and new ones per hour.
- **Failed routes by reason** (1.7.0 `PathInformation.m_TargetAvailability`): vehicles removed after a failed route
  (no route between existing places / no start / no end / no record: personal cars and taxis have no
  `PathInformation`) and failed cargo export / transfer choices (cargo hour log line).
- **City statistics** (the game's `CityStatisticsSystem`, latest sample, 32 per day): population, households, workers,
  unemployed, homeless, tourists, moved in / away, births, deaths, companies by type, lodging, transit passengers by
  mode, cargo by mode, trade, money. Values are the game's own; some may be totals since load or per parameter
  (check before using one as a rate).
- **Leisure (1.7.0):** the game's leisure visits per hour (counter delta) and venues / visitors / capacity by category,
  people at leisure by travel method, and their pending travel distance. Our existing leisure trip distance stays in
  `captures.csv`.
- **Warehouses and companies:** warehouses (storage companies other than cargo stations and outside connections):
  count, average fill, near empty / full; industrial and commercial companies with an input at zero stock. The
  effect of the trip limit's dropped goods shows here.
- **Cargo report additions:** `Street` (the entrance's street), `QueuedOnAccessAvg/Max/ExportAvg` (stopped trucks heading
  to the station with <= 2 km of route left: queues along loops and at airports that the 400 m gate measure misses).
- Desk check: trips live minutes to hours vs a 256-frame (1.4 min) sampler; queues on access roads last hours; leisure
  visits are cumulative counters read hourly; failure reasons are read when the vehicle is removed (every frame) and
  by the every-frame cargo choice sampler. Not built: cars searching for parking (no reliable flag found) and
  re-route failures by reason (`RerouteSystem` is routing code; the removals cover the failed cars).

- **First check in game (2026-12-05, Native, 3 game hours from Jan 12 17:45):** fingerprint, failure reasons,
  warehouses and companies work; mod CPU ~0.1% as before. Cargo vehicles heading to stations: 972 `DeliveryTruck`,
  0 `CargoTransport`, 6 other (the open question is settled: the truck share is right). Failed-route removals 9-15/h,
  all "no route between existing places" (trucks / service; no personal car). Three fixes, same day:
  (1) **finished-trip times are censored**: average car trip rose 44 -> 77 -> 112 min over the first three hours
  (3.4 km straight in 112 min: cars drive for hours in this city), and finished trips (~400/h) explain only ~750 of
  ~9,150 cars on the road. "Compare from hour 3" was wrong. Added trips still under way per kind (count, average age,
  over 1 h / 2 h, started before watching) so the numbers can be checked from hour 1 and the settling is visible.
  (2) The game's company counts and trade are stored per resource (read 0): dropped, companies counted from entities.
  (3) `LeisureState` exists only for park-district visitors (none in this city), so "at leisure" read 0; added people
  by trip purpose (all modes), on their way vs at the place, and citizens wanting to go out (`Leisure` component).
  The game's leisure counters showed only 4-21 visits/h over 78 venues in a 436k city and no car trip was for leisure:
  to be confirmed with the purpose counts.
- **Second check (2026-12-05, run 20261205-083910, Native, 2 game hours):** all three fixes read right. The
  fingerprint comparison works ("same save start, game version, mods and network as run 20261205-082322").
  Cars on road 8,827 vs car trips under way 8,959 (the books balance); 7,463 of them over 1 h old and 5,249 started
  before watching, so finished-trip times need many game hours to settle (watch `CarOpenStartUnseen` -> 0).
  **Leisure hardly happens in Barrier Island:** 199-312 people on their way to leisure, 1 at a leisure place, ~1,500-2,100
  wanting to go out, against 78 leisure venues with 1,700 capacity for 435k people (1.7.0 picks venues by capacity
  and crowding). This city can't show whether live routing moves leisure destinations; a city with more parks and
  venues is needed for that question. `PeopleOtherThere` (70k -> 101k in the evening) is mostly sleeping (lumped
  into "Other"; split it out if it matters).
- Same save, different start? This Native run had 11,854 vehicles at 19:00; the Dec 3 1.7.0 Native run 10,250 at the
  same game hour (+15%). The save or start point changed between them; the fingerprint now records this.
- Warm-up and the influx from the map edge (user noticed many cars coming in from outside). Two separate things:
  - Load transient: the 1.6.4 Native 380 h run had 8,076 vehicles at 18:00 on day 1 and 13,794 on day 2, a peak of
    ~15.4k on days 3-4, then ~10-11k by days 8-10. The first game day after load is not representative.
  - City growth: in 1.7.0 a moving-in household spawns at an outside connection and drives or travels to its new home
    with purpose "going home"; it is flagged moved-in only on arrival (`CitizenTravelPurposeSystem`). Barrier Island
    grows ~900 people per game hour (433,193 -> 439,521 from 17:45 to 23:00) with 32k people travelling home against
    1-3k commuting. This does not stop after a warm-up; all runs from the same save get the same influx.
  - Decision: add an origin split (driver's / citizen's household: resident, arriving, moving away, commuter, tourist,
    no household) to `diagnostics.csv` so the influx is measured, not guessed; then warm up one game day in Native,
    save that as the baseline save, and run every test from it, comparing hour by hour at the same game time.
  - First hour with the origin split (run 20261205-085712, 22:00-23:00): of 9,606 cars on the road, 8,329 (87%)
    belong to arriving households, 1,135 to residents, 47 moving away, 17 tourists, 0 commuters. People on their way:
    16,184 arriving (16,143 of them "going home") vs 18,978 residents. Cars run at 23% of the speed limit with 16%
    queued, at night. Only 24 arriving car trips finished, but that is censored (watching began 73 min earlier).
    The top bottlenecks lead into Blackwood Springs (Maple / Rosecliff Highway junction 81% to it, Dale Highway).
    Car traffic in this save is mostly the move-in convoy, not residents' daily trips. Open question: does it drain
    (a district filling up) or stay (a standing jam)? Watch `CarArrivingOnRoadAvg` and `CarArrivingOpen120Plus` over
    the warm-up day before making the baseline save.
  - After 30 game hours (same run): it does not drain, it plateaus. Arriving cars on the road 8,329 -> ~11,500, flat
    for the last ~12 hours (11,260-11,610); all cars 9.6k -> 12.9k; residents' cars flat at ~1.1k. About 1,200 arriving
    car trips finish per hour, taking 450-530 game minutes (7.5-9 h) for 6-7 km straight; 9,000 of 11,500 open arriving
    trips are over 2 h old. Little's law agrees (11.5k / 1.2k per hour = ~9.6 h). Residents' car trips are slow too
    (250-370 min) because they share the jams. Cars at ~20% of the limit, 16-19% queued; trucks fell from 27% to 23%
    of the limit. Bottlenecks: 64-92% of their queues come from outside the city, heading to Blackwood Springs,
    Cherry Street and Kingsgate Street. Population +~1,000/h throughout; households 230.2k -> 243.6k but flat for the
    last 6 hours. Failed-route removals unchanged (11-18/h, one 30).
  - Reading: the save sits in a steady move-in queue (arrivals spawn at the map edge and need ~8 game hours to reach
    their homes through the entry jams). It is the city's steady state at this demand, not a load artifact. The 1.6.4
    380 h run had the same shape (peak days 3-4, lower by days 8-10), so it may ease only over several game days as
    demand falls.
- **Native baseline 1.7.0 (run 20261205-102420, save "LTR baseline 1.7", starts 2031-01-02 21:25).** 51 game hours,
  no gaps, Native only. The fingerprint warned against the warm-up run (4102 -> 4089 road pieces, +5 km of car lanes,
  population 436,720 -> 480,192), which is expected: the baseline save was made after the warm-up and road edits.
  Averages per game hour (finished-trip times are censored until about hour 12; car trips started before watching
  were down to ~600 by hour 24 and 120 by hour 48):

  | | h0-12 | h12-24 | h24-36 | h36-48 |
  |---|---|---|---|---|
  | Cars on road | 12,252 | 11,912 | 12,062 | 13,301 |
  | of them arriving | 10,891 | 10,676 | 10,875 | 12,018 |
  | of them residents | 1,188 | 1,101 | 1,036 | 1,109 |
  | Car queued % / speed % of limit | 17.9 / 20.2 | 16.6 / 20.5 | 15.2 / 21.8 | 18.5 / 20.1 |
  | Arriving car trip min (trips/h) | censored | 417 (1,052) | 477 (1,247) | 478 (1,213) |
  | Resident car trip min (trips/h) | censored | 264 (223) | 273 (212) | 299 (215) |
  | Trucks on road, queued %, speed % | 2,272, 21.3, 24.3 | 2,374, 28.0, 21.7 | 2,488, 25.5, 22.2 | 2,503, 21.3, 23.5 |
  | Truck trip min (trips/h) | 113 (728) | 166 (821) | 171 (885) | 162 (935) |
  | Bus queued % / speed % | 20.0 / 24.1 | 33.2 / 20.5 | 26.2 / 22.1 | 31.2 / 19.7 |
  | Failed-route removals/h, accidents/h | 12.4, 0.8 | 10.9, 0.8 | 11.4, 0.8 | 11.5, 1.1 |

  Population 481,384 -> 510,267; households flat at ~255.6k from hour ~27; `MovedIn` falling 26.1k -> 22.5k.
  Drift within Native: arriving cars rose ~10% in hours 36-48 (Maple / Rosecliff Highway "worse", 102.6 stuck/h
  in the last 3 h). Day 2 against day 1 at the same hour differs by up to ~10% in cars on road, so a mode effect on
  car counts smaller than that is noise. Compare the 24 h mode runs with Native hours 0-24 hour by hour; trip times
  only from hour ~12.
- **Eager + cargo trip limit + truck sharing, 1.7.0 (run 20261205-115124, same baseline save, fingerprint "same save
  start").** The combined setting ran first (the plan had plain Eager first). At its start the trip limit removed 384
  waiting truck-transfer trips at one train station. Against Native at the same game hours, hours 12-21 (h0-12 in
  brackets where it matters):
  - Cars on road 7,824 vs 11,831 (-34%); arriving 6,869 vs 10,596 (-35%); residents 851 vs 1,111 (-23%).
  - Car speed 29.4% vs 20.7% of the limit; queued 14.4% vs 16.7%. Arriving car trips 240 vs 407 min, 1,296 vs 989
    finished per hour; arriving trips over 2 h old 4,533 vs 8,336. Resident car trips 215 vs 253 min, but 198 vs 227
    per hour (fewer car trips; bus passengers +18%, taxi +13% on road).
  - Trucks: same number on road (2,354 vs 2,358), queued 10.3% vs 27.9%, speed 32% vs 22%, trips +28% per hour,
    trip 128 vs 163 min. Industry with an empty input 154 vs 214. Buses queued 16.8% vs 35.0%.
  - Costs: cars waiting for a route 34 vs 27 (re-paths), failed-route removals 14.2 vs 11.3 per hour, accidents
    1.4 vs 0.8 per hour (small numbers).
  - The drop is immediate: in the first hour arriving cars on road 7,887 vs 11,101 and cars already on the road at
    load (`CarOpenStartUnseen`) 6,710 vs 10,047, so ~3,300 pre-existing arriving trips ended within about an hour.
    They arrived, not vanished: `MovedIn` (counted only when a citizen reaches the new home) 29,436 vs 26,133,
    households 252,337 vs 249,058, arriving people on their way 13,751 vs 18,650; personal-car failed removals 0 in
    both. The mod only marks paths obsolete (no deletes), so the fresh paths got them home: whether by driving a
    better route or parking earlier and walking is not measured (arriving trip km 5.4 vs 6.4 hints at both).
  - Every difference above is 2-4x the ~10% Native day-to-day noise.
  - The Eager+ run ended at 33 game hours.
- **Plain Eager, 1.7.0 (run 20261205-124419, same baseline save, "same save start", cargo trip limit and truck
  sharing off), 123 game hours, no gaps.** Three-way comparison over the 33 game hours all runs share, hours 12-33:

  | | Native | Eager + cargo | Eager |
  |---|---|---|---|
  | Cars on road (arriving / residents) | 11,949 (10,767 / 1,041) | 7,794 (6,892 / 799) | 7,379 (6,538 / 749) |
  | Car queued % / speed % | 15.9 / 20.9 | 14.2 / 29.3 | 12.0 / 30.4 |
  | Cars waiting for a route | 28.6 | 35.7 | 44.2 |
  | Arriving car trip min (per hour) | 444 (1,103) | 267 (1,314) | 265 (1,330) |
  | Resident car trip min (per hour) | 274 (206) | 223 (191) | 220 (183) |
  | Truck queued % / speed % | 26.7 / 21.9 | 10.4 / 32.0 | 12.3 / 31.1 |
  | Truck trips per hour / trip min | 842 / 168 | 1,050 / 131 | 993 / 138 |
  | Bus queued %, bus passengers | 29.6, 6,938 | 17.9, 8,512 | 17.0, 8,807 |
  | Failed-route removals/h, accidents/h | 11.6, 0.8 | 13.5, 1.1 | 13.4, 1.4 |
  | Industry with an empty input | 216 | 167 | 179 |
  | Population (avg) | 497,301 | 504,471 | 504,881 |

  - Routing alone gives nearly all of it: cars, arrivals, residents, buses and most of the truck gain (queued 26.7%
    -> 12.3%). The cargo features add a little for trucks on top (queued 12.3% -> 10.4%, trips +6%, trip -5%,
    empty-input industry -7%), each within the ~10% run-to-run noise, from one run each. Their cost: the trip limit
    dropped ~7.2M units of goods at the start (a one-off, clearing an existing backlog; later only small clears).
  - Eager stays stable for 123 hours: car speed 29-31% of the limit, truck queued 11-13% (15.6% in the last block),
    bus queued 14-19%, failed-route removals easing 17 -> 12/h. Arriving cars drain slowly (7,058 -> 5,201) while
    the city keeps growing (population 490,619 -> 576,365; Native reached 510,732 by hour 48, Eager 517,889 at the
    same block, +2%). Moves in per day dip in the middle (22k) and rise again from hour ~96 (28-31k).
  - Reading (not yet decided with the user): plain Eager's routing is the effect; the cargo features are an optional extra for cities with cargo
    station backlogs, not needed for the traffic gain.
  - User (2026-12-05): queues at cargo stations bother players even when the city-wide numbers are fine, so judge
    the cargo features by the queue at each station's entrance, not only city-wide truck stats.
  - Per station (cargo.csv, same 33 game hours, N / Eager+cargo / Eager): trucks stopped on the last 2 km to any
    station, summed: 37.3 / 39.7 / 39.8; at the gates 5.3 / 1.7 / 2.2. Neither setting reduces the visible pile-up;
    it moves between stations.
    - Briar Rose Street train station (the busy one): trucks heading 532 / 284 / 336, export share 420 / 144 / 178;
      stopped on the last 2 km avg 19.0 / 21.3 / 30.7, max 143 / 80 / 81; gate max 96 / 11 / 5. Routing gets trucks
      out of the city jams and up to the entrance, so the queue there grows; the cargo features take a third off it.
      0% of exporters pick the nearest open station (+1.6-2.0 km); they choose Briar Rose for its terms. The
      highways into Briar Rose Street (Harborview, High, Embershade) are in the top bottlenecks.
    - Ashbourne Street station: last 2 km 16.7 / 3.2 / 3.7 (max 87 / 23 / 29). Routing fixes it.
    - Harbor: gate max 23 / 9 / 16. International Airport: 0.0 / 10.3 / 2.7 (max 1 / 70 / 35), the cargo features
      send it trucks. Embershade Street station: 459 / 10 / 478 waiting trips (only the trip limit clears its backlog),
      then 4.1 stopped (max 27).
  - Reading: the station pile-up is a station-choice and access-road problem, not a route problem. A feature that
    makes the export / transfer station choice count the queue on the station's access road would target it.

### Design: station queue cost ("Spread cargo trucks over stations"), 2026-12-05, not built yet

**How the game picks a station (1.7.0f1, decompiled).** An exporter runs one route search from its building to
"any storage that takes this resource" (`ResourceExporterSystem.FindTarget`, weights time 0.01, behaviour 0.01,
money = transport cost, comfort 0.01). Each candidate starts with cost
`max(0, -2000 * freeShare + sellCost * amount * 0.01)` (`ResourcePathfindSetup.SetupResourceExportJob`), which is 0
for any station not close to full, so in practice **the station is picked by route cost alone**. Stations whose
waiting-trip list is at the game's limit, inactive buildings and stations with stops off are skipped. The search
ends at the station's truck spawn locations, reached over the lot's internal lanes (`PathfindTargetSeeker`, building
spawn locations; the game itself adds +500 to a spawn location that defers to a waiting access). The queue on the
street outside the gate is not in this cost except through the lanes' speed, and the queue moves slowly, so the
mod's jam penalty on the access road both under-counts it and pushes every other driver off that road.

**Idea.** Put the expected wait at the gate on the lanes *inside* the station's lot: only trips that end (or start)
at that station use them, so the queue becomes part of every route search that could choose the station (exports,
storage transfers, companies buying from it) and of nothing else.

- Signal per station (CargoReportSystem already samples it every 256 frames): trucks stopped on the last 2 km of
  their route to the station + at the gate, divided by the station's intake (arrivals per minute, smoothed). That
  is a wait in minutes, smoothed with a ~30 game minute time constant (no flip-flop between stations).
- Cost: lane time factor `1 + waitSeconds / freeSecondsThroughLot`, so the planner sees the queue as the extra
  time it really costs, no new strength knob. Clamped by the existing "Avoid jams up to" cap. Example, Briar Rose:
  ~31 trucks, ~1 arrival/min -> ~30 min -> +18 cost units for an export (time weight 0.01) against ~35-47 for a
  whole export route: enough to send it to an open station a few km further, not across the map.
- Applied in `LiveTrafficFlowSystem.ApplyLane` like the road marks (a lane -> factor map from a new
  `CargoStationQueueSystem`), so it composes with the live jam factor (max of the two) and with dithering.
- Lanes: car lanes of the station's internal roads (`SubNet` edges -> `SubLane` -> `CarLane`) and car lanes in the
  building's own `SubLane`. If a station has none, the feature does nothing there and says so in the log (this is
  the one fact the decompiled code does not settle; the first test run checks it).
- Re-routing: trucks already heading to a station cannot change destination by re-routing, so `RerouteSystem` must
  ignore this factor when it estimates the way ahead (else every rise re-routes all trucks heading there for
  nothing).
- Trucks leaving a station also cross these lanes; the cost is the same for all their destinations, so it does not
  change their choices.
- Only while the mod is active (not Native); a setting next to the two cargo settings, independent of them.

**Logging (cargo.csv / log):** per station `QueueWaitMinEst`, `QueueLaneFactor`, `QueueLanes` and lane metres; a
start-of-run line per station with the internal car lanes found.

**Test (one run, from "LTR baseline 1.7"):** Eager + this setting, trip limit and truck sharing off, 33 game hours;
compare per station with the plain Eager run (20261205-124419) at the same game hours. Success: Briar Rose
stopped on the last 2 km avg <= 15 (Eager 30.7) and max <= 40 (81); all stations summed < 30 (39.8); no other
station above 15 avg; city truck trip time within +5% of Eager (138 min); failed export choices not up. If the lot
has no internal car lanes, the log shows it in the first game hour and the run stops there.

**Correction before building (2026-12-05):** this duplicates "Share trucks between cargo stations" (truck sharing
v2, above), which already prices each station's expected wait into the export choice (through the station's sell
cost, the one input of the Burst export search the mod can change). It was on in run 20261205-115124. Why it only
took a third off the Briar Rose queue (cargo.csv, that run):
- Its queue signal misses this queue. A truck counts as "at the gate" only when stopped within 400 m straight-line
  (`kGateDistance`). Briar Rose's queue stands on the access road: 4-45 trucks stopped on the last 2 km of route,
  but 0.1-1.5 within 400 m. Those trucks are forecast as still driving (straight km x minutes per km).
- So the station never counts as busy (>= 3 at the gate on average, `kBusyGate`), its intake is never learned
  (`SharingIntakePerHour` -1 all 33 hours) and the forecast uses the default 40 trucks/h while it takes in 51-90.
- Result: `SharingExpectedWaitMin` 0 in most hours at Briar Rose while 30-45 trucks stood on the access road;
  extra cost 0 then. At Beech Street (the airport) it worked as meant (wait 50-120 min, extra cost 9-19).
- It acts on exports only. At Briar Rose transfer and buying trucks are about half of those heading there
  (transfers 54-98, buying 39-101, exports 45-290 per sample), so even a correct wait leaves part of the queue.

**Decision (user, 2026-12-05): fix truck sharing's queue signal first; the lot-lane design above waits.** Build it
only if transfer and buying trucks still queue after this fix (it would steer all three; building both now would
leave one test unable to say which helped).

**Truck sharing v3 (built 2026-12-05, `CargoSharingSystem`):**
- A truck counts as waiting to get in when stopped within 400 m straight-line *or* on the last 2 km of its route
  (same 2 km and route walk as the cargo report's QueuedOnAccess). Busy hours (>= 3 waiting on average) and so the
  learned intake now come from the access-road queue too.
- The expected wait is at least the wait of the queue standing there now (waiting trucks / intake). The forecast
  only knows trucks already on their way, so it let a standing queue drain even while new trucks kept it standing.
- Unchanged: exports only, 0.17 cost per wait minute, cap 60, smoothing, sell-cost lever, originals back before
  every save.
- Test: one run from "LTR baseline 1.7", Eager + truck sharing, trip limit off, 33 game hours, against plain Eager
  (20261205-124419) station by station. Success as in the design: Briar Rose stopped on the last 2 km avg <= 15
  and max <= 40, all stations summed < 30, no other station above 15 avg, city truck trip time within +5% of Eager,
  failed export choices not up. Also check `SharingIntakePerHour` is learned at Briar Rose and
  `SharingExpectedWaitMin` follows its queue. If Briar Rose improves but its transfer/buying trucks still queue,
  that is the case for the lot-lane cost.
- First hours of that test (run 20261205-160940, hours 1-5 vs plain Eager): Briar Rose's intake learned (80-86/h),
  its queue on the last 2 km 6.9 / 17.5 / 13.7 / 1.9 / 0.9 vs 14.4 / 32.0 / 9.5 / 4.3 / 6.6, Ashbourne Street about
  half. But the International Airport (entrance Beech Street) kept queuing (14-21, max 34; user's screenshot of the
  loops at Brookside Highway / Thornton Street): sharing held extra cost 5 -> 37 on it in hours 2-4, yet new exports
  chosen there stayed 72-73/h (plain Eager 67-87) while nearer stations taking the goods were open (0% picked the
  nearest, +2 km). Open: does the extra cost reach the export search at all?

**Truck sharing v4, prove-it (built 2026-12-05; user: "first prove it works, then make it work more effectively;
approach this aggressively and dial back where needed").** Values are deliberately strong, to be dialled back once
the effect is shown:
- 0.5 cost per minute of expected wait (was 0.17), cap 150 (was 60; a whole export route costs ~35-80).
- The queue's cost to others puts a station at the cap: any truck waiting to get in on a highway lane, or 10+
  other vehicles (not heading there) standing still on the lanes the trucks wait on, or a waiting truck not moved
  for 30 game minutes (gridlock). Logged once when it starts: "Cargo sharing: ...'s queue blocks others".
- Lever check, hourly per station (log "Cargo sharing check" and cargo.csv): the station term the game's export
  search computes now from the live sell costs and stock for a usual load of each good, against the extra cost
  meant (`SharingTermAvg`, `SharingTermMin`, `SharingGoodsCovered` of the goods stored, `SharingGoodsReached` = at
  least half the meant cost). If the meant cost is high but the term stays near 0, the lever does not reach the
  choice and no weight will help.
- Also per station: `SharingWaitingOnHighwayAvg`, `SharingOthersBlockedAvg`, `SharingLongStoppedAvg`,
  `SharingSpillPct`.
- Still exports only (transfers and buying trucks are not steered).
- Test: after run 20261205-160940 reaches 33 game hours, deploy, then one run from "LTR baseline 1.7", Eager +
  truck sharing, trip limit off, 33 game hours, against plain Eager and against v3 (20261205-160940) per station.
  Proof it works: new exports to a station at the cap fall well below the plain Eager rate at the same hours, and
  the term check shows the cost arriving. Then look at the price: extra truck km, truck trip times, and whether the
  queue only moved to another station. Dial back from there.
- v3 result after 18 game hours (run 20261205-160940; user: "the traffic got really bad on the cargo station"):
  stopped on Briar Rose's last 2 km, hours 7-18: 9-64 avg (max 99 at hour 8) vs plain Eager 15-44 (max 74), about
  the same on average. Its extra cost stayed 2-13 (expected wait 11-75 min x 0.17), and new exports there did not
  fall (13-78/h vs 20-63). The International Airport got no exports from hour ~9 in both runs; they went to Briar
  Rose (export trucks heading there 156-221 vs 126-214).
  - The lever does work where the cost got big: Vermont Street station, extra cost 11-28 (wait 67-165 min) in
    hours 9-12, new exports 77 -> 58 -> 29 -> 21 -> 13 (plain Eager 25-43), and its queue stayed small.
  - So v3 sees the queue but prices it too low to move exporters at Briar Rose. v4's weights are the answer to
    test; 18 hours of v3 are enough to show this (proposed to stop it there and run v4).

- **v4 prove-it result after 17 hours** (run `20261205-164511`, same save, Eager + truck sharing, no trip limit;
  compared hour by hour with plain Eager `124419` and v3 `160940`, game hours 22:00-15:00):
  - The lever is now applied as meant: the hourly check shows the export search sees the station term equal to the
    meant cost (Ashbourne 130.7, Harbor 48.5, Briar Rose 137.5 avg). Only 12 of 31 stored goods have a usual load, so
    the rest are not priced.
  - It moves exporters: new exports to Briar Rose 24.8/h (plain Eager 32.1, v3 34.3), Ashbourne 28.5 (41.6).
    Hickorywood and Strawberry gained (2.6 -> 11.3, 18.4 -> 24.1).
  - It does not shorten the Briar Rose queue: trucks stopped on its last 2 km averaged 33.3 (max 148) vs 26.7 (max
    74) plain Eager; leaving out the first 3 hours, 25.5 vs 27.6 vs v3 26.9, the same. Arrivals there fell 56 -> 45/h
    with the queue unchanged. (First reading was "set by the station's intake"; wrong, see the next point.)
    Export trucks are only about 2/3 of that queue; transfer and buying trucks are not steered by sharing.
  - **Where the Briar Rose queue really is:** not at the station. Trucks at its gate averaged 0.4 (hourly max 1-6)
    in all three runs; DeliveryTruckAISystem unloads at the path end at once, so the lot has no wait of its own. The
    trucks "stopped on the last 2 km" stand in the Brookside Highway jam (and Harborview / Embershade Highway), cause
    "slow traffic" 85-100%. Those queues go to the west map edge (30-54%), Vermont Street station (Harborview, 24-41%)
    and Elm Street; Briar Rose trucks are only 7-27% of them. Brookside Highway queue, hours 6-13: v3 76-178 cars
    and in the top 5 every hour; v4 60-130 and in the top 5 in 6 of 13 hours (Harborview took its place). Exports
    sent to the map edge instead may use the same highway west.
  - **Correction (user, 2026-12-05): the station does cause that jam.** The 7-27% above counted only trucks going
    *to* Briar Rose. Counting both directions (the report's "By street": to Briar Rose Street + from Cargo Transfer
    Station), station traffic is about 35-65% of the Brookside Highway queue in most hours of both v3 and v4, and
    60-95% in the first hours. So the station's trucks are a main cause, as the user said, not passers-by.
  - Why v4 still did not shorten it: sharing steers only exports. Trucks heading to Briar Rose are about 120-137
    export, 75-85 buying and 75-90 transfer, plus the trucks leaving it; v4 cut arrivals 56 -> 45/h, roughly a
    fifth of the station's inbound stream and less of its total traffic.
  - Levers for buying and transfer trucks (code read, 1.7.0f1): buyers and storage transfers use the same weights
    as exports (time 0.01, money = transport cost). Buyers add the station's TradeCost.m_BuyCost x amount x 0.01;
    transfers add SellCost (sending to it) or BuyCost (taking from it). But m_BuyCost is also charged to the buyer
    per unit (ResourceBuyerSystem) and lerped into the buyer company's own BuyCost, which is saved and drives the
    high-transport-cost warning, so raising it leaks into companies and saves. A cost on the station's own lot
    lanes reaches every truck kind without touching the economy, but at time weight 0.01 it needs a very large
    offset (about 100 s per cost unit) to match a sharing price of 150.
  - Side effect: in hours 11-14 export choices went 456 to stations / 590 to the map edge vs v3 579 / 477, so about
    120 exports in 4 hours went to the outside instead of another station (longer truck trips across the map).
  - Briar Rose was in "spill" 97% of the time, Ashbourne 66%, Beech 33%: the one-truck-on-highway trigger fires
    almost always, which caps several stations at once and flattens the steering between them.
  - Reading (not yet decided with the user): sharing is proven as a lever but it is the wrong lever for the Briar
    Rose queue on its own, because it moves only exports. The next step is to steer buying and transfer trucks too;
    the lot-lane cost (which earlier looked like a duplicate of sharing) is the candidate that covers them without
    an economy side effect. Spill should still need several trucks, not one.

**Station queue price, prove-it (user: "Yes, build it", 2026-12-05; `CargoLotCostSystem`, option "Price cargo station
queues for all trucks", off by default, only while the mod is on):**
- Lanes: car lanes in the station building's `SubLane`, in its `SubNet` roads and junctions, and in its installed
  upgrades. The start-of-run log line per station gives lanes, metres and free seconds; "No lot lanes" there means it
  cannot work at that station.
- Signal: truck sharing's measurement (expected wait for a truck sent now, at least the standing queue; "spill").
  `CargoSharingSystem` now measures while either option is on and changes sell costs only with truck sharing on.
- Price: lane time factor 1 + 255 x pressure, pressure = wait / 30 min (1 on spill), smoothed 0.3 per 512 frames, off
  below 0.05. Past the "Avoid jams up to" cap. Extra route cost = 0.01 x free seconds through the lot x (factor - 1),
  so its real size depends on the lot; logged per station.
- Lanes on the lot's own roads are also written by `LiveTrafficFlowSystem`, which now takes max(jam, lot price).
- Re-routing and the demand forecast count these lanes at the speed limit (`RouteEstimate.ElementSeconds`): the price
  is for choosing a station, a truck already heading there can't avoid it.
- Saves: lane flow offsets are saved by the game, so the original values go back before every save, when the option
  goes off and on unload (as truck sharing does with sell costs).
- Truck sharing dial-back in the same build: spill needs >= 5 waiting trucks on a highway or >= 3 not moved 30+ min
  (was 1 of either), or >= 10 others blocked (unchanged).
- cargo.csv: `LotLanes`, `LotMeters`, `LotPricedPct`, `LotPressureAvg`, `LotMaxExtraCostAvg`. Log: "Cargo lot cost: ..."
  lines when a station gets or loses its price.
- Test plan (one run, "LTR baseline 1.7", Eager + station queue price, truck sharing OFF so the result is this lever
  alone, trip limit off, ~17+ game hours; compare with plain Eager 124419 and v4 164511 at the same hours):
  (1) the first hour's log shows lot lanes and a usable max extra cost at Briar Rose (if it is only a few cost units
  the lot is too short and the run can stop there); (2) buying and transfer trucks heading to Briar Rose fall, not only
  exports; (3) Briar Rose stopped on the last 2 km and the Brookside Highway jam (bottleneck report, share to / from
  the station) fall; (4) side effects: where the goods go instead (other stations, map edge), city truck trip time.

- **Station queue price, first 15 game hours** (run `20261205-191406`, Eager + station queue price, sharing and trip
  limit off; start 21:29 vs 21:25 for the others, 4 game minutes later; same hours as plain Eager `124419` and v4):
  - Lot lanes: 260 per Cargo Transfer Station (3.2 km), harbor 401, International Airport 750, Airport 211. Prices
    started within seconds (Briar Rose, Ashbourne, Harbor); Briar Rose priced 100% of samples, pressure 0.88.
  - Briar Rose, avg over 15 h (Eager / v4 / lot): arrivals 53.7 / 43.5 / 27.4 per h; new exports 33.5 / 24.8 / 11.3;
    export trucks heading 163 / 152 / 94; buying 88 / 79 / 68; transfer heading 79 / 66 / 79, and transfers chosen
    into it went UP (28.7 / 15.1 / 39.5). So exports and buying moved, transfers did not.
  - Its queue on the last 2 km: hours 0-1 higher (54, 66: trucks already on their way), hours 5-11 avg 14.8 vs Eager
    36.4 (-59%) and v4 ~27; hour 12 back to 40. Brookside Highway in the top-5 bottlenecks 5 of 13 hours, none 9-12.
  - Side effects: Ashbourne arrivals 57 -> 31; Strawberry and Vermont now queue a little (access avg 5.0 and 2.2, max
    24 / 26, from ~1 and 0.2); exports to the map edge up (hours 2-9: 134-197 per hour vs 105-166 in v4); city truck
    trip time hours 8-13 +5-8% vs Eager (132-139 vs 120-136 min).
  - Reading (not yet decided with the user): the lever works for exports and buying and the queue fell in the middle
    hours; transfers ignore it and even rise (to check: the transfer search's own station term may outweigh it, or
    transfers are chosen from the station's side, where the lot is at the start of every route). Keep running to
    see whether hour 12's return holds.

- **Why no trucks go to the airports (user question, 2026-12-05, run 191406, same in Native / Eager / v4):**
  - International Airport (Beech Street, air+train): 47-49 arrivals/h until ~03:00, then none. Closed to exports
    (>= 10 own trips waiting) from 03:00-04:00 on: 16-36 storage-transfer trips waiting, its 8 trucks 100% busy,
    round trip ~370 game min. Its own fleet cannot keep up with transfers out, so the game stops sending exports.
    That is what "Keep cargo stations open" (trip limit) is for; it was off in these runs.
  - Airport (Wood Street, air, x 2649 z 615): 0 export choices in every run, Native included. Warehouses pick it as
    a transfer source ~75 times an hour (same warehouse pairs every hour), but no truck ever goes and its own trucks
    stay idle, so those transfers seem to fail. Storage limit not found (FullPct -1).
  - **Code check (1.7.0f1), likely cause: the Wood Street airport has no storage capacity for goods** (the report
    reads its StorageLimitData as 0 or missing: FullPct -1 in every run; every other station has a limit). With limit
    0 the game's rules leave it no road cargo:
    - Exports (`SetupResourceExportJob`): a station is a target only if limit - stock >= the load; 0 - stock never is.
    - Transfers into it (`SetupStorageTransferJob`): amount = min(load, limit/goods - stock) <= 0, so none.
    - Transfers out of it: the search counts stock *plus pending requests* (incoming ones too), so warehouses keep
      picking it (~75/h, same pairs every hour). The trip is only made when real stock >= the request
      (`CarStorageTransferRequestSystem`), which never happens: its ~53 transfer requests stay all run, 0 trips.
    - Not verified at run time: limit 0 vs no StorageLimitData at all (if missing, exports would pass the check, so
      0 export choices points to 0). Why 0 (no cargo upgrade on this airport, or this airport type carries no
      goods) is prefab data, not code; to check in game. Not caused by the mod (Native the same).
  - User's screenshot of the International Airport (Beech Street) info panel: storage 253 / 800 t over 31 goods,
    raw goods 0 kg, Steel 30 t, Textiles 27.2 t, Timber 25 t, Pharmaceuticals 24.3 t. The transfer rules give each
    good limit / goods = 800 / 31 = ~25.8 t (`SetupStorageTransferJob` num7); above that the station sends the
    surplus to warehouses by truck. With several goods at or over 25.8 t and only 8 trucks (round trip ~370 min),
    its transfer trips pile up (16-36 waiting) and close it to exports. So its closing comes from a small per-good
    share, not a lack of total space (only 32% full).

- **Station queue price run closed (user, 2026-12-05) after 33 game hours** (to 2031-01-04 06:00): Briar Rose queue
  on the last 2 km, hours 5-33 (26 paired hours) avg 24.6 vs plain Eager 35.6 (-31%); worse than Eager in hours
  13-16 (55-57 vs 35-43), much better 21:00-01:00 (2-18 vs 13-51). Arrivals there 38-50/h vs Eager 60-89.
- **Next run, set up 2026-12-05 (user: "Yes, set it up"):** "LTR baseline 1.7", Eager + station queue price +
  "Keep cargo stations open" (trip limit), truck sharing off, Statistics panel on; no deploy needed. ~24 game hours.
  Question: with stations no longer closed by their own transfer backlog (International Airport, Embershade Street),
  does the export load spread so Briar Rose's queue falls further with shorter truck trips than the price alone?
  Compare per station with the price-only run (191406) and plain Eager (124419) at the same game hours: closed %,
  trips waiting, new exports and arrivals per station, Briar Rose QueuedOnAccess and Brookside Highway in the
  bottleneck report, exports to the map edge, city truck trip time; TripLimit* columns for goods returned/dropped.

- **Price + "Keep cargo stations open", first 20 game hours** (run `20261205-202815`, "same save start" as 191406;
  vs price-only 191406 and plain Eager 124419 at the same hours):
  - Stations reopen: International Airport closed 78% (Eager) / 71% (price) -> 0%, trips waiting 53 / 23 -> 5.5,
    new exports 15.7 / 10.3 -> 35.2 per h; Embershade Street closed 100% -> 37%, trips waiting 444 -> 10, takes
    exports again (9.9/h), arrivals 6 -> 25/h. Stations closed most of the hour: 0 from 08:00 on (was 1-2).
  - Briar Rose queue on the last 2 km, hours 05-17: Eager 36.7, price 29.0, price + trip limit 22.4 (-39% vs
    Eager). Hours 22-04 both price runs are worse than Eager (34 / 33 vs 12), and 13:00-16:00 both spike to 43-57
    (Eager 16-43): two open questions.
  - City truck trip time hours 05-17: 129.4 min vs Eager 132.4 and price 133.6: the trip limit removes the price's
    longer truck trips.
  - Cost of the trip limit: per hour it cancels 46 trips at Embershade and 23 at the airport; goods that did not fit
    back into stock are lost: ~76k units/h at Embershade and ~78k at the airport (TripLimitDroppedUnits). To weigh.
  - Run complete at 25 game hours (to 2031-01-03 22:00). Hours 18-22 Briar Rose queue 2.9-11.7 (Eager same hours
    11.9-50.8, price only 13.6-35.1).

- **Two open questions checked (user: "look into both", 2026-12-05):**
  - **The station queue price halves the station's own intake.** Briar Rose gate queue (stopped within 400 m) in
    both price runs 2-8 avg (max 8-18) from 23:00 on vs 0.2-0.6 in plain Eager; arrivals ~40/h while 40-55 wait,
    against 60-97/h in Eager. Early hours the waiting trucks stand on Brookside Highway (52-89% of that jam bound
    for Briar Rose). Likely mechanism (code, not seen directly): the flow offset multiplies the time of every lot
    lane, so every route into the station minimises lot metres: trucks pick the nearest entrance / loading spots and
    the station's own trucks the nearest exit, instead of spreading as the game does. The price's strength comes
    from lot metres, so strong and harmless conflict.
  - Paired 27 hours, Briar Rose (Eager / trip limit (115124, its sharing v2 was mostly inactive) / price + trip
    limit): access queue hours 05-00 34.3 / 23.2 / 16.7, hours 22-04 12.4 / 10.5 / 34.0; gate 0.32 / 0.45 / 3.54;
    arrivals 75 / 66 / 42 per h; city truck trip 134.2 / 128.6 / 131.9 min. The trip limit alone does most of the
    good without the intake loss.
  - **Trip limit's lost goods:** by design it returns goods only up to the level where the station starts sending
    goods out again (80% of its per-good share, at most 200,000) and drops the rest, so that returning them does not
    start new transfers out at once. Embershade and the International Airport are above that level all the time,
    so most of what is cancelled there is dropped (~76-78k units an hour each).
  - Proposed (not yet decided with the user): (1) price only the lot's entry lanes (where a public road enters the
    lot): every inbound truck crosses one, routes inside the lot and trucks leaving are untouched; log each
    station's entry lanes and the most cost they can carry, and drop the lot price if that is too weak to matter;
    (2) trip limit returns goods up to the station's real per-good space and drops only what does not fit, with a
    log of stock levels when it drops; the cost is more cancel-and-requeue churn.
  - **Built both (2026-12-06), user agreed.** (1) `CargoLotCostSystem.Collect` finds entry lanes: lot lanes (building,
    upgrades, their sub-nets) whose start node is the end node of a public lane, or a node owned by a public road
    entity (nodes of the lot's internal roads that are not lot-owned, the roads at those nodes, each building's
    `m_RoadEdge` and its nodes). From each entry it walks forward over lot lanes and prices lanes that start within
    `kEntryMeters` = 200 m (prove-it value), so each inbound route carries about the same priced length and the choice
    inside the lot stays the game's. Outbound-only lanes are not priced. Log per station at load: all lot lanes,
    entry lanes, priced lanes and metres, seconds per arriving truck, and the most route cost (255 offset); "No entry
    lanes found" if none. New cargo.csv columns `LotEntries`, `LotAllLanes` (`LotLanes`/`LotMeters` now = priced).
    (2) `CargoTripLimitSystem` returns goods up to the per-good share (limit / stored goods), the real space; drops
    only the rest. New columns `TripLimitDropTrips`, `TripLimitDropStockMax`, `TripLimitSpace`, and the same in the
    detailed hourly log line. Risk to watch: a station refilled to its share may start new transfers out at once
    (churn); `TripLimitRemovedTrips` against the combined run (202815) shows it.
  - Test: one run, Eager + "Price cargo station queues" + "Keep cargo stations open", sharing off, statistics on, from
    "LTR baseline 1.7". Compare paired hours with trip limit only (115124) and combined (202815): Briar Rose arrivals
    (must stay near 66/h, not 42), gate and access queues both day and night, dropped units at Embershade and the
    International Airport (should fall sharply), `HeadingBuyingAvg`/`HeadingTransferAvg`, city truck trip time.
    First check the load log: every transfer station must have entry lanes, and the full-price cost must be well
    above the sell-term scale; if it is a few units, the entry price is too weak and the lot price goes.
  - **Entry-price run (20261206-071154), 23 paired hours (Eager 124419 / trip limit 115124 / combined 202815 /
    entry price + new trip limit):** Briar Rose arrivals 63 / 55 / 34 / 39 per h, gate queue 0.3 / 0.5 / 3.7 / 11.6,
    access queue 28.7 / 19.2 / 23.5 / 46.4; Ashbourne arrivals 61 / 59 / 35 / 49, gate 0.7 / 0.7 / 2.6 / 9.4. The
    entry-only price (at most +46 route cost, ~1/14 of the old lot-wide price) cuts intake and lengthens the queue
    just like the lot-wide one, so the "trucks minimise lot metres" explanation is at best incomplete: flow offsets
    only change pathfinding (checked: no driving code reads `m_FlowOffset`), yet the station takes in fewer trucks.
    Mechanism unknown. City truck trip 127.7 / 122.7 / 125.8 / 128.0 min. Verdict: the lot price hurts in both forms.
    Trip limit with goods kept up to the real space: Embershade dropped units 77k -> 3.9k per h (closed 17% vs 28-30%,
    arrivals 34 vs 28-30 per h); the International Airport still drops ~120k per h because its per-good space is small
    (25.8 t over 31 goods) and stays full. International Airport had 0 entry lanes found (not priced this run).
  - **Removed the station queue price (2026-12-06, user agreed).** Both forms cut the stations' intake and lengthened
    the queue they were meant to shorten. `CargoLotCostSystem`, the option `CargoLotCost`, the lot-lane exceptions in
    the flow / reroute / forecast systems and the `Lot*` cargo.csv columns are gone (the code is not kept in the repo;
    the design and results are here). Cargo station queues are measured again only with truck sharing on. Kept: the
    trip limit with goods returned up to the per-good space, and its drop columns. Open question for later: why a
    pathfinding-only price inside the lot lowers a station's intake.
  - **Trip limit with goods back up to the real space, alone (run 20261206-081055), 24 paired hours vs Eager 124419
    and old trip limit 115124:** Briar Rose arrivals 64.0 / 55.5 / 55.2 per h, gate 0.3 / 0.5 / 0.5, access queue
    29.6 / 18.6 / 22.3 (the price runs' intake loss is gone, so the price caused it). City truck trip 127.7 / 122.7 /
    124.9 min, trucks queued 10.8 / 9.3 / 9.4%. **Embershade got worse:** closed 53% vs 29% (old rule), arrivals 21
    vs 30 per h. Hours 3-11 were better than the old rule; from 13:00 it was closed 80-100% for 9 hours. No goods
    dropped, but trips removed doubled (90-143/h, 2-3.4M units back per h): returned goods keep the stock high, the
    station keeps queuing transfers out, and waiting trips sit at 11-13 (closing limit 10) between trims. The old
    cap (the level where the station starts sending out) worked by dropping goods: ~85 t/h, ~8% of what is
    cancelled. International Airport drops ~110k/h under both rules (its 800 t over 31 goods is really full).
  - **Reverted to the old cap (user, 2026-12-06).** The drop columns stay; `TripLimitSpace` now holds the return cap.
    Shipping plan: trip limit (old cap) is the cargo fix; truck sharing stays optional, off by default.
  - **Trip limit + truck sharing v4 (run 20261206-094609), 32 paired hours vs Eager 124419 / trip limit 115124:**
    Briar Rose access queue 31.2 / 21.5 / 13.3 with arrivals 65.6 / 60.2 / 56.4 per h; city truck trip 129.7 / 124.8
    / 122.1 min, trucks queued 10.9 / 9.8 / 7.8%, truck trips 972 / 1004 / 1069 per h. Downside: Embershade closed
    43% vs 29% with the trip limit alone. Ashbourne new exports 40 -> 33, Vermont 17 -> 21.
  - **Decision (user, 2026-12-06): ship both on by default** ("Keep cargo stations open" + truck sharing). Neither
    was in the published 1.2.0, so every player gets them on. Follow-up: Embershade closing more with sharing.

### Player request: steer trucks away from busy cargo stations and warehouses (2026-12-13)

Forum (szczky): jams at freight stations, ports, airports and all warehouses; asked that a destination with many
requests be skipped for another with the same function. Code check (1.7.0f1, `ResourcePathfindSetup`), per truck kind,
which station / warehouse term the game's choice reads and whether the mod can change it:
- **Exports:** `m_SellCost` (truck sharing's lever, proven). For warehouses the term is
  `max(0, -2000 x free share + sell term)`: the -2000 x free share bonus wipes out any price we could add unless the
  warehouse is nearly full. Not usable for warehouses.
- **Storage transfers *into* a storage (station or warehouse):** `0.01 x amount x max(0.1, m_SellCost)`, added
  without a clamp (next to the game's up to -1000 bonus for how much of the load it can take). **Truck sharing already
  reaches these at stations**: the earlier "exports only" note was wrong. Evidence: transfers chosen into Briar Rose
  28.7/h plain Eager vs 15.1/h with sharing v4 (run 164511). Extending the same price to warehouses would steer
  transfers into them.
- **Transfers *out of* a storage (picking goods up):** the term is `max(0.1, -m_BuyCost)`, so 0.1 for any positive
  buy cost: no trade-cost lever.
- **Buying trucks (companies buying from a station / warehouse):** only `m_BuyCost`, which is also charged per unit
  and copied into the buyer's own BuyCost (economy, saved). Ruled out as before.
- `m_SellCost` is read only by route choices (exports, transfers, post) and debug views, never charged as money. Side
  effect: each storage transfer lerps both sides' sell cost toward the other's (`StorageTransferSystem` 613/619), so a
  priced station passes part of its price to warehouses that trade with it (decays 1% per storage update). Already
  true of truck sharing today.
- The lot-lane price (removed 2026-12-06) is not an option: it cut the stations' intake.
- So: the one clean addition is truck sharing for warehouses (signal = trucks waiting to get in, as for stations;
  price on transfers into them). Buying trucks and pickups stay unsteered.

**Warehouse sharing, prove-it (user: "Yes, build it", 2026-12-13; branch `release/1.4.0`; option "Share trucks between
warehouses (test)" `CargoShareWarehouses`, off by default):**
- Warehouses = storage companies with a `PropertyRenter`, not cargo stations, not outside connections. Trucks target the
  company (`TripNeededSystem.SpawnDeliveryTruck`), so `CargoSharingSystem` maps the target to the rented building for
  its position. Same forecast and spill rules as stations; default intake 20/h until learned (guess).
- Price only when the expected wait is >= 10 min or the queue spills (hundreds of warehouses; one truck at the door is
  normal). Same 0.5 per wait minute, cap 150, smoothing 0.3.
- Lever: sell cost = max(original, 0.1) + extra cost / (0.01 x usual transfer-in load of that good). Usual load = slow
  average of positive `StorageTransfer.m_Amount` (the transfer search's `m_Value`), sampled every 256 frames while the
  search is pending. A good with no load seen yet is not priced (`PriceGoodsCovered` shows it). Originals back before
  every save, on option off and on unload, as for stations.
- Measured (not priced) whenever the Statistics panel is on, so a comparison run without the option has the same data.
  Station sharing now also measures (forecast columns in cargo.csv) with the panel on and truck sharing off; it only
  prices with truck sharing on.
- `warehouses.csv` (hourly, Statistics panel on; first hour and hours where the run changed are skipped): id, name,
  X/Z, goods, fill (adjusted limit as the game counts it), trucks heading by kind (transfer in / pick-up / buying /
  other), waiting at the gate (avg/max), on a highway, others blocked, arrivals, learned intake, expected wait, extra
  cost, priced %, spill %, the price the transfer search sees for a usual load (`PriceTermAvg`, goods reached /
  covered), and transfer choices: into it / picked up from it (chosen by other storages), sent out / received (chosen
  by itself; not steered). `CargoChoiceSystem` counts those every frame.
- Test plan (revised with the user, 2026-12-14): **run B only first**: from "LTR baseline 1.7", defaults (Eager + "Keep
  cargo stations open" + truck sharing) + warehouse sharing on, Statistics panel on, ~24 game hours. Side effects are
  compared with the earlier run `20261206-094609` (same settings without warehouse sharing, same save start, game
  1.7.0f1): station queues (cargo.csv) and city truck trip time (captures.csv), paired game hours. That run has no
  warehouse queue data (warehouses.csv did not exist), so B alone shows: (1) lever: `PriceTermAvg` close to
  `ExtraCostAvg` where priced; (2) `TransfersInChosen` before vs after a warehouse gets its price; (3) how many
  warehouses get priced and how often they flip (log lines). First hour of B: the log shows "Warehouse sharing on" and
  warehouses.csv has rows with transfer-in trucks. **Run A** (same, warehouse sharing off, measuring only) only if B
  works and we need the size of the effect on warehouse queues (`WaitingAvg`/`WaitingMax` per warehouse, match by X/Z).
- **Run B, first 19 game hours (run `20261214-194018`, 2026-12-14): nothing for the lever to act on in this city.**
  - Storage transfers *into* a warehouse chosen by another storage: **0** in 19 hours (the only choice the price
    reaches). Warehouses pull goods themselves instead: 2,434 receives chosen by the warehouses, 305 sent out, 63
    pick-ups. They are nearly empty (median 3% full), so they ask for goods; nobody sends goods to them.
  - Trucks heading to the 55 warehouses (all summed, per hour): buyers 84, other deliveries 101, loaded transfer trucks
    13 (those come from the warehouses' own receive requests). None of these read the sell cost.
  - Queues are small: ~10 trucks waiting at all warehouses together, worst gate 3-13. Ten warehouses got a price at
    some point (two started at 38-54 from the spill rule, then fell to ~0); `PriceGoodsCovered` was 0 for half the
    priced rows because no transfer-in load was ever seen.
  - Reading: in this city warehouses are not a congestion source and the one steerable choice does not happen. The
    feature cannot help here. A city like the forum player's may differ (full warehouses receiving goods from
    stations), but nothing in our data shows that.
- **Removed the warehouse price (user, 2026-12-14).** The option `CargoShareWarehouses`, the transfer-load sampler and
  the warehouse branch of the sell-cost lever are gone (design and results stay here). Kept as measurement: warehouses
  in `CargoSharingSystem`'s forecast (never priced) and `warehouses.csv` while the Statistics panel is on, without the
  price columns (`Pricing`, `ExtraCostAvg`, `PricedPct`, `SpillPct`, `PriceTerm*`; the header change moves the old
  file to `warehouses-<time>.old.csv`). Station sharing also measures with the panel on and truck sharing off.

**Forum player's save, read offline (2026-12-15; szczky, 561k people, 18 cargo stations):** player says sharing is on but
trucks only pick nearby stations. The `.cok` was decoded without the game (zip; zstd blocks per archetype, layout in
`EntityDeserializer`; prefab names in the `PrefabSystem` block). Not loaded: it lists 84 asset mods and MapExt2, none
installed here. One snapshot; a save does not show whether sharing was on or the learned intakes.
- The 10 "Logispace Logistics Center" are cargo stations (`CargoTransportStation`), so sharing covers them.
- The far train station (2850, 4466) is used: 103 export trucks on the way (median 4.4 km straight line, nearest
  station 1.2 km), 2 waiting. Of all export trucks to stations, 402 of 1,258 go to the nearest one.
- The busiest, train station (-2189, 2182): 458 trucks heading there, 277 waiting; 256 of the 458 are buying trucks,
  which sharing cannot steer.
- **Cap saturation (estimate with our rules, default intake 40/h):** 10 of 18 stations meet the spill rule (>= 10
  others stopped on the waiting trucks' lanes) and would all get the flat 150. A station with 277 waiting then costs
  the same as one with 26-48, so among those distance decides again. The wait alone would price them 20 to ~208.
- Cargo lines in that save: one cargo train line serves all 3 train stations, the harbour and 5 outside connections.
  The busiest station holds 31.9M goods, the other near one 2.9M; buying trucks heading there 256 vs 56. Guess, not
  tested: buyers follow the stock, so a separate line per station could spread them. The 10 Logispace centres are on no
  cargo line and own no trucks (goods leave only when someone collects them), yet ~690 export trucks head there.
- Candidate fix (not built): while the queue spills, 150 **plus** the wait price, with a higher cap. Not the wait price
  instead of 150: Briar Rose spills at waits of only ~26-39 min (wait price 13-20), so that would weaken sharing there.
- Can our own city test it? cargo.csv, all runs with the spill columns: never more than 3 of 8 stations at a cost of
  100+ in the same hour; two or more in 5 of 21 hours (20261214-194018), 9 of 42 (20261206-094609), 10 of 40
  (20261206-171406). Those runs can be the "before" for one run with the fix. Stress variant (needs its own "before"
  run): switch off Vermont Street station (-5963, -619) in a copy, which should push its ~60 export trucks to the others.

**Forum player's cargo.csv before / after changing the cargo train lines (2026-12-16):** same history in both files; "after"
= run `20261215-214657` (29 game hours), "before" = the last runs with the same 18 stations (30 hours, 20261214-104851,
20261214-182920, 20261215-061835). What exactly was changed is not in the file.
- Sharing was on throughout and reaches the export search (about 19 of 20 goods at the train stations).
- **Cap saturation confirmed:** on average 11 of 18 stations at an extra cost of 100+ in the same hour (before 7-15, after
  8-13); the busiest train station (-2189, 2182) at 150 in every hour.
- **The line change is not proven to have helped.** Busiest station, trucks waiting on the last 2 km, in ~8-hour blocks:
  before 352 / 317 / 273 / 219, after 135 / 117 / 135 / 129. It was already falling, with no jump at the change (buying
  trucks 172 in the last hour before, 167 in the first after). Buying trucks then fell to ~44.
- The harbour (-1489, 5474) got worse for 8 hours: 177 waiting (before 19-30), then 56. All 18 stations: 919-1180
  before, 762-935 after.
- **Corrects the offline estimate above:** the busiest station takes in ~120 trucks/h, not the assumed 40, so "150 plus
  the wait price" gives it ~185, not ~358. It would mostly move Logispace 9 (-2607, 1084) to ~303 and Logispace 5 to ~201.
- **Flaw found in the sharing price (code + loads in the save):** the sell cost is set so the *average* load of a good pays
  the meant cost. The game's term is `max(0, -2000 x free share + sell x load x 0.01)`, so with much free space a load
  slightly below average pays far less and one slightly above far more. Of 946 export trucks to stations (loads mostly
  3,360-4,000), at a meant cost of 150: about half would pay under 135 (50% at half free, 54% at 90% free), 13% over 300
  at 90% free. The same formula applies in every city.
- **Built instead of "150 plus the wait" (2026-12-16, deployed locally, not yet tested in game):** the sell cost is set for
  a load between the usual one and a small one, by how close the extra cost is to the cap (`PricedLoad`). Small load = 10th
  percentile of the last 64 loads seen per good, at least 3/4 of the median. Pricing every station for a small load was
  rejected: at a meant cost of 20 and 95% free space trucks would pay 135 on average. Simulated on the player's 946
  trucks at a meant cost of 150: paying under half falls from 5 / 18 / 32% to 0% (30 / 60 / 95% free space), but paying
  over 100 more than meant rises from 2 / 14 / 18% to 18 / 31 / 42%. The cap (150) is unchanged.
- New measurements: cargo.csv `SharingTermSmallLoad`, `ChoiceLoadAvg`, `ChoiceTermAvg`, `Priced*` (what the exports that chose
  a priced station paid, against the cost meant); log "Cargo hour": load and km of exports that went "elsewhere".
- Test: one run, "LTR baseline 1.7", usual settings, against 20261214-194018 (21 h, same save). Baseline there: 149 export
  choices per hour to cargo stations, 134 elsewhere (47%), 1.1 stations at an extra cost of 100+ in an average hour.
  Good: fewer new exports to the capped station, `PricedUnderHalfPct` near 0. Bad: "elsewhere" clearly above 47%, longer
  trips. With so few capped stations, this city shows the pricing works, not how much a city like the player's gains.

**Load-size pricing tested (run 20261217-064814, 44 h, own city): no measurable gain (2026-12-17).**
- Against 20261206-094609 (40 common hours) / 20261214-194018 (19 h; that run still had warehouse sharing on): trucks heading
  852 -> 857 / 836 -> 883, waiting on the last 2 km 30.5 -> 35.2 / 30.1 -> 37.6, new exports 159 -> 157 / 151 -> 154 per hour.
  Exports leaving without a cargo station 47% (before 48%), so no overpricing either.
- The ~3,300 exports that chose a priced station paid ~0 of the extra cost (`PricedPaidAvg`). Trucks that do pay go elsewhere
  (a route costs only ~50 in total), so this column only shows who slipped through: it can't show the whole effect. New
  exports do fall at the cap: Briar Rose 92 an hour at no extra cost, 16 at 140+, 0 in several hours.
- Two ways through, found in the code: (1) **every purchase at the station halves the good's sell cost**
  (`ResourceBuyerSystem`, lerp 0.5; storage transfers too). Because the sell cost must first cancel the free-space bonus,
  half of it means no extra cost until our next update (every 256 frames). 14 of 43 hourly checks at the cap caught a good
  near 0. (2) A good is not priced until one of its exports is seen; that check also runs only every 256 frames, so 4 of 31
  goods were priced in the first hour, 14 after 20 h, 19 at the end. How much each one lets through is not measured.
- **Built (2026-12-17, deployed locally, not yet tested in game):** the sell costs are put back every 16 frames, right after
  `ResourceBuyerSystem` (`UpdateAfter`, same interval, so same offset); export loads are read every 16 frames, and a good
  not seen yet is priced for a 4,000 load. Cap (150) and load-size pricing unchanged. New cargo.csv columns:
  `SharingHeldPct` (how often the cost was really in place, all goods) and `SlipWiped` / `SlipUnseen` / `SlipOther`.
- Test: one run of 20+ game hours from "LTR baseline 1.7", against 20261217-064814 (same build otherwise) and
  20261206-094609. Good: `SharingHeldPct` near 100, fewer new exports and a shorter queue at Briar Rose Street and the
  International Airport. Bad: stations swing between empty and full, more exports leave without a cargo station (was
  47%), or the queue just moves. Then lower the cap.

**Holding the cost every 16 frames works (run 20261217-081545, own city, 21 common hours, first 2 skipped, 2026-12-17).**
- Against 20261217-064814 (same save and settings, leaks open) / 20261206-094609: waiting on the last 2 km 37.2 -> 25.3 /
  32.5 -> 25.3, waiting on a highway 28.9 -> 17.0 / 25.8 -> 17.0, heading 882 -> 813 / 882 -> 813, arrivals per hour
  255 -> 246 / 262 -> 246. `SharingHeldPct` 99.9 (lowest hour 99).
- International Airport: waiting 12.9 -> 4.9, export trip 229 -> 181 min. Briar Rose: waiting 16.1 -> 11.3, 246 -> 229 min.
  The hours at the cap fell too (average extra cost 87 -> 55 and 109 -> 74).
- Exports that chose something other than a cargo station: 47% -> 50% (last 10 hours 49% both). They go 2.5-2.8 km on
  average, so probably mostly warehouses in the city, not trucks leaving by road (destination type not measured).
- Still open: the two busiest stations swing (Briar Rose 0 to 99 new exports an hour), as they did before. The cap acts as an
  on/off switch; a lower cap or slower changes may smooth it. One run per version, so small differences are noise.

**szczky's city on 1.4.0 (forum, cargo.csv sent 2026-12-18; run 20261217-162208, 19 game hours, 18-19 stations).**
Compared with their last 1.3 run (20261215-214657), same hours of day, first 2 hours skipped. Caveats: one run each,
3 game days later, and they added a cargo harbour (-5038) during the 1.4 run.
- The fix holds: `SharingHeldPct` 99.8-100 in every row, `SlipWiped`/`SlipUnseen` 0.
- Queues near stations about halved, within 3-4 hours of loading: waiting on the last 2 km 889 -> 489, at the gate
  462 -> 186, other vehicles stuck behind station queues 593 -> 384, trucks heading to stations 2147 -> 1749.
- But stations took in a quarter fewer trucks: arrivals 833 -> 627 per hour, new exports to stations 582 -> 429. Where
  those exports went is not in cargo.csv (only in the log's "Cargo hour" line: "elsewhere" count and km). Export trips
  that did reach a station took about as long (120-160 min). 13 of 19 stations sat at the cap on average (was 11).
- **Flaw found: a station can stay at the cap for good.** Train station 1 (-2189, their busiest before) had spill 100%
  and cost 150 in every hour: about 30 other vehicles stood stopped on the lanes where its trucks wait (rule: 10 or more
  = spill). Its export trucks fell 180 -> ~10 and arrivals 119 -> ~30 an hour, while 40-55 buying trucks (not steered
  by price) kept coming. Its learned intake then fell 110 -> 30 per hour, because intake is learned from arrivals in
  any hour with 3+ trucks waiting, and those were buying trucks: fewer arrivals read as a smaller gate, which keeps the
  wait (and the cost) high. Our own city never showed it (others blocked 1-6, no station at spill all run).
- Ideas, not built: count "others blocked" only while the station's own steerable queue (export / transfer trucks) is
  long enough to cause it; learn intake only from hours when export trucks waited, or never let it fall below a recent
  peak; let the cost ease off after a few hours at the cap with no export trucks coming, to test whether the jam is the
  station's. Ask the player for Logs/LiveTrafficRouting.log to see where the missing quarter of exports went.
- **Built for 1.4.1 (2026-12-18, user: "Build the fix"):** the jam rule counts only trucks the cost can steer (exports,
  transfers in): 5+ of them on a highway lane, or 3+ not moved for 30 min, or other stopped vehicles >= 10 while 5+
  steerable trucks wait and they are at least a quarter as many as those vehicles. The learned intake falls at most 10%
  per game hour. Desk check on the hourly csv (export trucks only, so slightly stricter than the code): szczky 1.3 run
  334 -> 310 station-hours at the cap (real queues kept), 1.4 run 270 -> 222, train station 1 released after hour 9
  when its export trucks had left; our city 23 -> 16 (two small stations whose stopped vehicles came with 1 export truck).
  Measured in cargo.csv: `SharingSteerableWaitingAvg`, `SharingSpillOldRulePct`, and the city's exports by destination
  (`City*` columns: map edge / warehouse / other, km). Not yet tested in game. The log was probably gone (user), so the
  next csv from the player has to answer where skipped exports go.
- **1.4.1 test on our city (run 20261218-220331, 24 game hours, same save and settings as 1.4.0 run 20261217-081545):**
  no errors. Per game hour (first 2 skipped) vs 1.4.0: trucks heading to stations 817 -> 821, access queue 25 -> 28,
  others blocked 10.9 -> 11.6, arrivals 249 -> 256, exports choosing stations 148 -> 153: the same within noise, as
  expected (our city never had the lock-out). Jam rule new vs old per station (share of samples at the cap): -3959
  48% vs 55% (8 export trucks waiting on average, kept), airport -3410 41% vs 42%, 384 6% vs 23% and 1946 5% vs 11%
  (1-2 export trucks waiting: these were the false cases). Learned intake stayed steady (-3959 74 -> 67, no slide).
  Where skipped exports go in our city: ~150 an hour, ~87% to warehouses at ~2 km, ~13% to the map edge at ~5 km,
  ~0 other. The fix itself still needs szczky's city to confirm.

## Release 1.3.0 tested results (game 1.7.0f1, 2026-12-06)

- Native 20261205-102420 / Eager + cargo 20261206-094609 / Balanced + cargo 20261206-171406 (defaults), 39 paired
  game hours (captures.csv, diagnostics.csv). Jam warnings 55.4 / 16.9 / 40.9; queued 18.2 / 10.6 / 16.4%; speed
  21.4 / 32.3 / 25.0%; stuck cars removed 310 / 129 / 256 per h; car share 34.7 / 23.7 / 33.8%; truck trip 154 /
  122 / 130 min; trucks queued 25.0 / 7.8 / 14.0%; car queued 16.6 / 11.3 / 16.8%; sim fps 116 / 127 / 110.
- Balanced on game 1.7 is much weaker than in the 1.1 tests on 1.6 (jam warnings -26% vs -64%); its car queues are
  unchanged, the gain is mostly trucks and the cargo options. Eager's big numbers come partly from fewer people in
  cars. Kept Balanced as the recommended default (it barely changes how people travel); worth revisiting.
- **Correction and decision (user, 2026-12-06): Eager is the default from 1.3.0.** Eager's fewer people in cars is not
  a mode shift: residents travelling 25.1k vs 25.1k (mod off), people moving in travelling 10.6k vs 17.7k (they
  arrive faster), more at work (3534 vs 3342), population 503k vs 496k. Cost: local streets 38.6% vs 28.3% of
  traffic (Balanced 33.5%). Only new players and players who never picked a preset get it; Auto still starts from
  Balanced (not tested from Eager).
- Mod page (user, 2026-12-06): states plainly that live routing does not fix bottlenecks and points to the
  statistics panel's bottleneck finder; features listed one per line with the version they came in.

## Open / next

- Re-run the A/B (Native, Balanced, Eager) on the current build: car share, people walking, local streets, queued %.
- Decide whether the mode shift is acceptable (it is realistic) or the congestion cost should steer only route choice,
  not mode choice. Needs the Eager numbers first.
- Tune "Keep out of neighbourhoods" now that it is active.
- Check the new causes and advice in game (people crossing, lane and highway merges, buses / service vehicles, junction
  rules). Confirm that cargo trucks are `DeliveryTruck` (the truck share relies on it).
- Cargo report: check in game that the stations, kinds (train / ship / air) and truck counts look right, then record a "before" run for the cargo fixes.
- Ideas not built: weaving between close ramps (only the merge itself is detected); drawing the route at the lane edge
  so cars don't hide it; re-routing garbage / post / maintenance vehicles.
