using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Serialization;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using DeliveryTruck = Game.Vehicles.DeliveryTruck;
using DeliveryTruckFlags = Game.Vehicles.DeliveryTruckFlags;
using EconomyUtils = Game.Economy.EconomyUtils;
using InstalledUpgrade = Game.Buildings.InstalledUpgrade;
using Moving = Game.Objects.Moving;
using PathOwner = Game.Pathfind.PathOwner;
using PathElement = Game.Pathfind.PathElement;
using CarCurrentLane = Game.Vehicles.CarCurrentLane;
using Curve = Game.Net.Curve;
using NetCarLane = Game.Net.CarLane;
using NetCarLaneFlags = Game.Net.CarLaneFlags;
using Car = Game.Vehicles.Car;
using Target = Game.Common.Target;
using Owner = Game.Common.Owner;
using OutsideConnection = Game.Objects.OutsideConnection;
using PropertyRenter = Game.Buildings.PropertyRenter;
using SpawnableBuildingData = Game.Prefabs.SpawnableBuildingData;
using BuildingData = Game.Prefabs.BuildingData;
using PrefabRef = Game.Prefabs.PrefabRef;
using Resource = Game.Economy.Resource;
using ResourceExporter = Game.Companies.ResourceExporter;
using Resources = Game.Economy.Resources;
using StorageCompany = Game.Companies.StorageCompany;
using StorageCompanyData = Game.Prefabs.StorageCompanyData;
using StorageLimitData = Game.Companies.StorageLimitData;
using TradeCost = Game.Companies.TradeCost;
using Transform = Game.Objects.Transform;
using TransportStation = Game.Buildings.TransportStation;
using TransportStationFlags = Game.Buildings.TransportStationFlags;
using TripNeeded = Game.Citizens.TripNeeded;
using UpgradeUtils = Game.Prefabs.UpgradeUtils;

namespace LiveTrafficRouting
{
    /// <summary>
    /// "Share trucks between cargo stations" (option, off by default; only while the mod is on): a soft booking system.
    /// The game sends each export to the open station with the cheapest route and ignores how long trucks will wait
    /// there. For each cargo station this estimates when every truck heading there arrives (straight-line distance x the
    /// station's learned minutes per km; trucks standing near the gate or on the last 2 km of their route arrive now),
    /// plays the queue forward in 15-minute
    /// slots with the station's learned intake per hour, and gives the station an extra cost equal to the expected wait
    /// in the slot when a truck chosen now would arrive (its usual trip time), priced like driving time. Exporters then
    /// weigh "drive + expected wait", as a forwarder picking a terminal would. The wait is at least that of the queue
    /// standing there now. Changes gradually; capped.
    /// <para>The export choice is Burst-compiled; the one input of it the mod can change is the station's learned sell
    /// cost (<c>TradeCost.m_SellCost</c>, read only by the station choices). The station term is
    /// <c>max(0, -2000 x free share + sell x amount x 0.01)</c>; the sell cost is set so that the term equals the extra
    /// cost for the usual export load of each resource. Original values are put back before every save
    /// (<see cref="PreSerialize"/>), when the option goes off and on unload. Side effect: storage transfers into a
    /// station with an extra cost drop. docs/decisions.md "Cargo stations".</para>
    /// <para>Warehouses (storage companies renting a building; trucks target the company) are measured with the same
    /// forecast while the Statistics panel is on, never priced: hourly <c>warehouses.csv</c>. A warehouse price was
    /// built and removed (2026-12-14): the one choice it could reach, another storage sending goods into a warehouse, did
    /// not happen in the test city. docs/decisions.md "Warehouse sharing, prove-it".</para>
    /// </summary>
    public partial class CargoSharingSystem : GameSystemBase, IPreSerialize
    {
        /// <summary>Forecast and new extra costs.</summary>
        private const int kInterval = 256;
        /// <summary>Put the held sell costs back this often. Every purchase at a station and every storage transfer moves
        /// the good's sell cost halfway to the real one, and as it must first cancel the free-space bonus, half of it is
        /// no extra cost at all: held every 256 frames, trucks slipped through until the next check (2026-12-17).</summary>
        private const int kHoldInterval = 16;
        private const double kMinutesPerFrame = 1440.0 / 262144.0;
        private const uint kFramesPerHour = 262144 / 24;

        /// <summary>Route-cost units per game minute of driving, so a minute of waiting costs the same as a minute of
        /// driving (Native run 2026-12-02: export choices cost ~28.5 for trips of ~170 min).</summary>
        /// <para>Prove-it value (2026-12-05, user: "first prove it works, then make it effective"): 3x the first
        /// value 0.17, which moved no exporters at the International Airport at extra costs of 23-37. Dial back once the
        /// effect is shown.</para>
        internal const float kCostPerWaitMinute = 0.5f;
        /// <summary>Safety cap on the extra cost (~13 km of driving in that run).</summary>
        /// <para>Prove-it value (2026-12-05): was 60. A whole export route costs ~35-80.</para>
        internal const float kMaxExtraCost = 150f;
        /// <summary>The queue costs others, not only the waiting trucks: when trucks waiting to get in stand on a
        /// highway lane, or at least this many other vehicles stand stopped on the lanes they wait on, or a truck has
        /// waited without moving for <see cref="kLongStopFrames"/>, the station goes to the cap (prove-it rule).</summary>
        private const int kBlockedOthers = 10;
        // Spill needs several trucks (2026-12-05: one truck on a highway lane put Briar Rose at the cap 97% of the time).
        private const int kSpillOnHighway = 5;
        private const int kSpillLongStopped = 3;
        /// <summary>Only trucks the extra cost can steer count for the jam rule: exports and transfers into the station.
        /// Trucks coming to buy or to pick up goods don't pay it. Other vehicles stuck behind the queue count only while at
        /// least this many steerable trucks wait to get in, and they are at least a quarter as many as those other
        /// vehicles (szczky's city on 1.4.0, 2026-12-18: a train station stayed at the cap for 19 game hours with 3-10 export
        /// trucks among 30-70 stopped vehicles, in ordinary traffic; its exports fell from ~180 on their way to ~10).</summary>
        private const int kSpillSteerable = 5;
        private const int kBlockedPerSteerable = 4;
        /// <summary>The learned intake falls at most this share per game hour: a gridlock hour, or an hour in which the
        /// cost sent exports elsewhere, does not make the gate look slow for good (same city: intake 110 -> 30 per hour).</summary>
        private const float kIntakeMaxDropPerHour = 0.1f;
        private const uint kLongStopFrames = 262144 / 48;   // 30 game minutes
        /// <summary>Share of the way the cost moves to its target at each check: gradual up and down, no rush.</summary>
        private const float kSmoothing = 0.3f;
        private const float kMinExtraCost = 0.5f;
        /// <summary>Forecast: 24 slots of 15 game minutes (6 hours).</summary>
        private const int kSlots = 24;
        private const float kSlotMinutes = 15f;
        /// <summary>A truck (almost) standing still this close to the station, or with this little of its route left, is
        /// waiting to get in. The route test catches queues that stand on the access road (Barrier Island, Briar Rose
        /// Street, 2026-12-05: 4-45 trucks stopped on the last 2 km, 0-1.5 within 400 m; with only the distance test the
        /// station never counted as busy and its wait read 0). Same 2 km as the cargo report's QueuedOnAccess.</summary>
        private const float kGateDistance = 400f;
        private const float kAccessRoute = 2000f;
        private const float kStoppedSpeed = 1f;
        /// <summary>Starting values until a station's own are learned (2026-12-02 runs: ~55 min per straight km, trips
        /// 120-200 min, gates taking in 40-75 trucks per game hour under load).</summary>
        private const float kDefaultMinutesPerKm = 50f;
        private const float kDefaultTripMinutes = 120f;
        private const float kDefaultIntakePerHour = 40f;
        /// <summary>An hour counts as "the gate was busy" (arrivals = intake capacity) with at least this many trucks
        /// waiting to get in on average (near the gate or on the last 2 km of their route).</summary>
        private const float kBusyGate = 3f;
        /// <summary>A station "takes exports" (can get an extra cost) with at least this many export trucks on their way.</summary>
        private const int kActiveHeadingMin = 5;
        /// <summary>The game closes a cargo station to exports at this many waiting own trips.</summary>
        private const int kExportQueueLimit = 10;
        /// <summary>Fullness bonus in the game's export choice: <c>-2000 x free share</c>.</summary>
        internal const float kFullnessWeight = 2000f;
        // The last export loads seen per resource (for the size of a small load), and how many are needed to trust it.
        private const int kLoadHistory = 64;
        private const int kLoadHistoryMin = 10;
        // Load assumed for a good until its first export is seen (a full small truck), so no good is ever free of the cost.
        private const float kDefaultLoad = 4000f;
        /// <summary>Warehouses: starting intake until learned (guess; their gates are smaller than a station's).</summary>
        private const float kDefaultWarehouseIntakePerHour = 20f;

        private struct StationInfo
        {
            public Entity m_Station;
            public Resource m_Stored;
            public bool m_OpenByGame;   // fewer than 10 own trips waiting and its stops active
            public bool m_Warehouse;
        }

        private struct CostKey : IEquatable<CostKey>
        {
            public Entity m_Station;
            public Resource m_Resource;
            public bool Equals(CostKey other) => m_Station == other.m_Station && m_Resource == other.m_Resource;
            public override int GetHashCode() => m_Station.GetHashCode() * 397 ^ ((ulong)m_Resource).GetHashCode();
        }

        private struct Change
        {
            public Entity m_Station;
            public Resource m_Stored;
            public float m_Penalty;     // > 0: hold this extra cost; 0: put the original values back
        }

        private struct Tracked
        {
            public Entity m_Station;
            public uint m_First;
            public uint m_Last;
            public float m_FirstKm;
            public uint m_StoppedSince; // frame it stopped (0 = moving)
            public bool m_Fresh;        // seen from the start of its trip (not already driving when watching began)
        }

        /// <summary>A truck heading to a station: its estimated minutes to arrival (0 = waiting at the gate).</summary>
        private struct Arrival
        {
            public Entity m_Station;
            public float m_Minutes;
            public bool m_Export;
            public bool m_AtGate;
            public bool m_OnHighway;    // waiting to get in, on a highway lane
            public bool m_LongStopped;  // waiting to get in, not moved for kLongStopFrames
            public Entity m_Lane;       // lane it waits on (when waiting)
            public byte m_Kind;         // 0 export / other delivery, 1 transfer in, 2 pick-up (transfer out), 3 buying
        }

        /// <summary>Lanes trucks wait on -> their station, for counting the other vehicles stuck there.</summary>
        [BurstCompile]
        private struct WaitLanesJob : IJob
        {
            [ReadOnly] public NativeList<Arrival> m_Arrivals;
            public NativeParallelHashMap<Entity, Entity> m_WaitLanes;

            public void Execute()
            {
                m_WaitLanes.Clear();
                for (int i = 0; i < m_Arrivals.Length; i++)
                {
                    Arrival a = m_Arrivals[i];
                    if (a.m_AtGate && a.m_Lane != Entity.Null) m_WaitLanes.TryAdd(a.m_Lane, a.m_Station);
                }
            }
        }

        /// <summary>Other vehicles standing still on lanes where trucks wait to get into a station (not heading there
        /// themselves): what the station's queue costs the rest of the city.</summary>
        [BurstCompile]
        private struct BlockedJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<CarCurrentLane> m_CurrentLaneType;
            [ReadOnly] public ComponentTypeHandle<Moving> m_MovingType;
            [ReadOnly] public ComponentTypeHandle<Target> m_TargetType;
            [ReadOnly] public NativeParallelHashMap<Entity, Entity> m_WaitLanes;
            public NativeParallelHashMap<Entity, int> m_Blocked;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (m_WaitLanes.IsEmpty) return;
                NativeArray<CarCurrentLane> lanes = chunk.GetNativeArray(ref m_CurrentLaneType);
                NativeArray<Moving> movings = chunk.GetNativeArray(ref m_MovingType);
                NativeArray<Target> targets = chunk.GetNativeArray(ref m_TargetType);
                for (int i = 0; i < lanes.Length; i++)
                {
                    if (!m_WaitLanes.TryGetValue(lanes[i].m_Lane, out Entity station)) continue;
                    if (math.length(movings[i].m_Velocity) >= kStoppedSpeed) continue;
                    if (targets.Length != 0 && targets[i].m_Target == station) continue;
                    m_Blocked.TryGetValue(station, out int n);
                    m_Blocked[station] = n + 1;
                }
            }
        }

        /// <summary>A truck that reached its station (disappeared while heading there).</summary>
        private struct Reached
        {
            public Entity m_Station;
            public float m_Minutes;     // -1 when its start wasn't seen
            public float m_Km;
        }

        [BurstCompile]
        private struct SampleTrucksJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<DeliveryTruck> m_TruckType;
            [ReadOnly] public ComponentTypeHandle<Target> m_TargetType;
            [ReadOnly] public ComponentTypeHandle<Owner> m_OwnerType;
            [ReadOnly] public ComponentTypeHandle<Transform> m_TransformType;
            [ReadOnly] public ComponentTypeHandle<Moving> m_MovingType;
            [ReadOnly] public ComponentTypeHandle<PathOwner> m_PathOwnerType;
            [ReadOnly] public ComponentTypeHandle<CarCurrentLane> m_CurrentLaneType;
            [ReadOnly] public BufferTypeHandle<PathElement> m_PathElementType;
            [ReadOnly] public ComponentLookup<Curve> m_CurveData;
            [ReadOnly] public ComponentLookup<NetCarLane> m_NetCarLaneData;
            [ReadOnly] public ComponentLookup<CargoTransportStation> m_StationData;
            [ReadOnly] public ComponentLookup<Transform> m_TransformData;
            [ReadOnly] public ComponentLookup<StorageCompany> m_StorageCompanyData;
            [ReadOnly] public ComponentLookup<PropertyRenter> m_RenterData;
            public bool m_Warehouses;
            [ReadOnly] public NativeParallelHashMap<Entity, float> m_MinutesPerKm;
            public NativeParallelHashMap<Entity, Tracked> m_Tracked;
            public NativeList<Arrival> m_Arrivals;
            public uint m_Frame;
            public bool m_FirstSample;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<DeliveryTruck> trucks = chunk.GetNativeArray(ref m_TruckType);
                NativeArray<Target> targets = chunk.GetNativeArray(ref m_TargetType);
                NativeArray<Owner> owners = chunk.GetNativeArray(ref m_OwnerType);
                NativeArray<Transform> transforms = chunk.GetNativeArray(ref m_TransformType);
                NativeArray<Moving> movings = chunk.GetNativeArray(ref m_MovingType);
                NativeArray<PathOwner> pathOwners = chunk.GetNativeArray(ref m_PathOwnerType);
                NativeArray<CarCurrentLane> currentLanes = chunk.GetNativeArray(ref m_CurrentLaneType);
                BufferAccessor<PathElement> pathElements = chunk.GetBufferAccessor(ref m_PathElementType);
                for (int i = 0; i < trucks.Length; i++)
                {
                    DeliveryTruckFlags flags = trucks[i].m_State;
                    if ((flags & (DeliveryTruckFlags.DummyTraffic | DeliveryTruckFlags.Returning)) != 0) continue;
                    Entity target = targets[i].m_Target;
                    Transform station;
                    if (m_StationData.HasComponent(target))
                    {
                        if (!m_TransformData.TryGetComponent(target, out station)) continue;
                    }
                    else if (m_Warehouses && m_StorageCompanyData.HasComponent(target) && m_RenterData.TryGetComponent(target, out PropertyRenter renter) &&
                             m_TransformData.TryGetComponent(renter.m_Property, out station))
                    {
                        // A warehouse: trucks target the company, which rents the building (TripNeededSystem.SpawnDeliveryTruck).
                    }
                    else continue;
                    if (owners.Length != 0 && owners[i].m_Owner == target) continue;

                    float km = math.distance(transforms[i].m_Position.xz, station.m_Position.xz) / 1000f;
                    bool stopped = movings.Length != 0 && math.length(movings[i].m_Velocity) < kStoppedSpeed;
                    bool atGate = stopped && (km * 1000f < kGateDistance ||
                        (pathOwners.Length != 0 && pathElements.Length != 0 &&
                         RouteLeft(currentLanes.Length != 0 ? currentLanes[i] : default, pathOwners[i].m_ElementIndex, pathElements[i]) <= kAccessRoute));
                    float perKm = m_MinutesPerKm.TryGetValue(target, out float p) ? p : kDefaultMinutesPerKm;
                    bool export = (flags & (DeliveryTruckFlags.Buying | DeliveryTruckFlags.StorageTransfer)) == 0;
                    byte kind = (flags & DeliveryTruckFlags.StorageTransfer) != 0
                        ? ((flags & DeliveryTruckFlags.Buying) != 0 ? (byte)2 : (byte)1)
                        : ((flags & DeliveryTruckFlags.Buying) != 0 ? (byte)3 : (byte)0);

                    Entity truck = entities[i];
                    if (m_Tracked.TryGetValue(truck, out Tracked t) && t.m_Station == target)
                    {
                        t.m_Last = m_Frame;
                    }
                    else
                    {
                        t = new Tracked { m_Station = target, m_First = m_Frame, m_Last = m_Frame, m_FirstKm = km, m_Fresh = !m_FirstSample };
                    }
                    t.m_StoppedSince = stopped ? (t.m_StoppedSince != 0 ? t.m_StoppedSince : math.max(1u, m_Frame)) : 0u;
                    m_Tracked[truck] = t;

                    Entity lane = atGate && currentLanes.Length != 0 ? currentLanes[i].m_Lane : Entity.Null;
                    bool onHighway = lane != Entity.Null && m_NetCarLaneData.TryGetComponent(lane, out NetCarLane netLane) &&
                                     (netLane.m_Flags & NetCarLaneFlags.Highway) != 0;
                    bool longStopped = atGate && t.m_StoppedSince != 0 && m_Frame - t.m_StoppedSince >= kLongStopFrames;
                    // Every truck heading there uses the gate (exports, pick-ups, transfers), so all are in the forecast.
                    m_Arrivals.Add(new Arrival
                    {
                        m_Station = target, m_Minutes = atGate ? 0f : km * perKm, m_Export = export, m_AtGate = atGate,
                        m_OnHighway = onHighway, m_LongStopped = longStopped, m_Lane = lane, m_Kind = kind,
                    });
                }
            }

            /// <summary>Metres of route left: the rest of the current lane plus the path elements still ahead (stops
            /// counting past the access-road limit). Same as the cargo report.</summary>
            private float RouteLeft(CarCurrentLane lane, int elementIndex, DynamicBuffer<PathElement> path)
            {
                float left = 0f;
                if (lane.m_Lane != Entity.Null && m_CurveData.TryGetComponent(lane.m_Lane, out Curve c))
                {
                    left += c.m_Length * math.abs(lane.m_CurvePosition.z - lane.m_CurvePosition.x);
                }
                for (int k = math.max(0, elementIndex); k < path.Length && left <= kAccessRoute; k++)
                {
                    PathElement e = path[k];
                    if (!m_CurveData.TryGetComponent(e.m_Target, out Curve ec)) continue;
                    left += ec.m_Length * math.abs(e.m_TargetDelta.y - e.m_TargetDelta.x);
                }
                return left;
            }
        }

        /// <summary>Trucks no longer seen heading to their station got there (or were removed; both free the gate).</summary>
        [BurstCompile]
        private struct FinishJob : IJob
        {
            public NativeParallelHashMap<Entity, Tracked> m_Tracked;
            public NativeList<Reached> m_Reached;
            public uint m_Frame;

            public void Execute()
            {
                NativeArray<Entity> keys = m_Tracked.GetKeyArray(Allocator.Temp);
                for (int i = 0; i < keys.Length; i++)
                {
                    Tracked t = m_Tracked[keys[i]];
                    if (t.m_Last == m_Frame) continue;
                    m_Tracked.Remove(keys[i]);
                    float minutes = t.m_Fresh ? (float)((t.m_Last - t.m_First + kInterval) * kMinutesPerFrame) : -1f;
                    m_Reached.Add(new Reached { m_Station = t.m_Station, m_Minutes = minutes, m_Km = t.m_FirstKm });
                }
                keys.Dispose();
            }
        }

        /// <summary>Export loads per resource, from the companies choosing where to export (their amount is what the
        /// game's station cost is multiplied by).</summary>
        [BurstCompile]
        private struct SampleLoadsJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<ResourceExporter> m_ExporterType;
            public NativeArray<double> m_Sums;
            public NativeArray<int> m_Numbers;
            public NativeArray<int> m_Recent;       // 64 resources x kLoadHistory, written round and round
            public NativeArray<int> m_RecentSeen;   // loads written per resource

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<ResourceExporter> exporters = chunk.GetNativeArray(ref m_ExporterType);
                for (int i = 0; i < exporters.Length; i++)
                {
                    int bit = math.tzcnt((ulong)exporters[i].m_Resource);
                    if (bit >= 64 || exporters[i].m_Amount <= 0) continue;
                    m_Sums[bit] += exporters[i].m_Amount;
                    m_Numbers[bit] += 1;
                    m_Recent[bit * kLoadHistory + m_RecentSeen[bit] % kLoadHistory] = exporters[i].m_Amount;
                    m_RecentSeen[bit] = m_RecentSeen[bit] >= 1 << 20 ? kLoadHistory : m_RecentSeen[bit] + 1;
                }
            }
        }

        [BurstCompile]
        private struct SampleStationsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabType;
            [ReadOnly] public ComponentTypeHandle<TransportStation> m_TransportStationType;
            [ReadOnly] public BufferTypeHandle<TripNeeded> m_TripNeededType;
            [ReadOnly] public BufferTypeHandle<InstalledUpgrade> m_UpgradeType;
            [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabData;
            [ReadOnly] public ComponentLookup<StorageCompanyData> m_StorageData;
            public NativeList<StationInfo> m_Stations;
            public bool m_Warehouse;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);
                NativeArray<TransportStation> stations = chunk.GetNativeArray(ref m_TransportStationType);
                BufferAccessor<TripNeeded> trips = chunk.GetBufferAccessor(ref m_TripNeededType);
                BufferAccessor<InstalledUpgrade> upgrades = chunk.GetBufferAccessor(ref m_UpgradeType);
                for (int i = 0; i < entities.Length; i++)
                {
                    Resource stored = Resource.NoResource;
                    if (m_StorageData.TryGetComponent(prefabs[i].m_Prefab, out StorageCompanyData storage))
                    {
                        if (upgrades.Length != 0) UpgradeUtils.CombineStats(ref storage, upgrades, i, ref m_PrefabData, ref m_StorageData);
                        stored = storage.m_StoredResources;
                    }
                    bool stopsActive = stations.Length == 0 || (stations[i].m_Flags & TransportStationFlags.TransportStopsActive) != 0;
                    int waiting = trips.Length != 0 ? trips[i].Length : 0;
                    // A warehouse is never closed by the game's 10-trip rule (that is for cargo stations only).
                    m_Stations.Add(new StationInfo
                    {
                        m_Station = entities[i], m_Stored = stored, m_Warehouse = m_Warehouse,
                        m_OpenByGame = m_Warehouse || (stopsActive && waiting < kExportQueueLimit),
                    });
                }
            }
        }

        /// <summary>Holds the extra cost on busy stations (remembering the original values first) and puts the originals
        /// back on stations back to normal.</summary>
        [BurstCompile]
        private struct ApplyJob : IJob
        {
            [ReadOnly] public NativeArray<Change> m_Changes;
            public BufferLookup<TradeCost> m_TradeCosts;
            public NativeParallelHashMap<CostKey, float> m_Originals;
            [ReadOnly] public BufferLookup<Resources> m_ResourcesData;
            [ReadOnly] public BufferLookup<InstalledUpgrade> m_UpgradeData;
            [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabData;
            [ReadOnly] public ComponentLookup<StorageLimitData> m_LimitData;
            [ReadOnly] public NativeArray<float> m_TypicalLoad;
            [ReadOnly] public NativeArray<float> m_SmallLoad;

            public void Execute()
            {
                for (int c = 0; c < m_Changes.Length; c++)
                {
                    Change change = m_Changes[c];
                    if (!m_TradeCosts.TryGetBuffer(change.m_Station, out DynamicBuffer<TradeCost> costs)) continue;
                    // The station's storage limit as the export choice uses it (the whole limit, level 1, lot 1x1).
                    long limit = 0;
                    bool hasStock = m_ResourcesData.TryGetBuffer(change.m_Station, out DynamicBuffer<Resources> stock);
                    if (change.m_Penalty > 0f && m_PrefabData.TryGetComponent(change.m_Station, out PrefabRef prefab) &&
                        m_LimitData.TryGetComponent(prefab.m_Prefab, out StorageLimitData limitData))
                    {
                        if (m_UpgradeData.TryGetBuffer(change.m_Station, out DynamicBuffer<InstalledUpgrade> upgrades))
                        {
                            UpgradeUtils.CombineStats(ref limitData, upgrades, ref m_PrefabData, ref m_LimitData);
                        }
                        limit = limitData.m_Limit;
                    }
                    for (int bit = 0; bit < 64; bit++)
                    {
                        Resource r = (Resource)(1UL << bit);
                        if ((change.m_Stored & r) == Resource.NoResource) continue;
                        var key = new CostKey { m_Station = change.m_Station, m_Resource = r };
                        int index = -1;
                        for (int k = 0; k < costs.Length; k++)
                        {
                            if (costs[k].m_Resource == r) { index = k; break; }
                        }
                        if (change.m_Penalty > 0f)
                        {
                            // Sell cost so that the station term equals the extra cost for a load of this size; smaller
                            // loads pay less, bigger ones more.
                            float load = PricedLoad(m_TypicalLoad[bit], m_SmallLoad[bit], change.m_Penalty);
                            if (limit <= 0 || !hasStock) continue;
                            float free = math.max(0f, (float)(limit - EconomyUtils.GetResources(r, stock)) / limit);
                            float original = m_Originals.TryGetValue(key, out float o) ? o : (index >= 0 ? costs[index].m_SellCost : 0f);
                            float target = math.max(original, (change.m_Penalty + kFullnessWeight * free) / (0.01f * load));
                            if (!m_Originals.ContainsKey(key)) m_Originals[key] = original;
                            if (index >= 0)
                            {
                                TradeCost t = costs[index];
                                t.m_SellCost = target;
                                costs[index] = t;
                            }
                            else
                            {
                                // A missing entry reads as zero costs (EconomyUtils.GetTradeCost); keep the buy cost at zero.
                                costs.Add(new TradeCost { m_Resource = r, m_SellCost = target });
                            }
                        }
                        else if (m_Originals.TryGetValue(key, out float original))
                        {
                            if (index >= 0)
                            {
                                TradeCost t = costs[index];
                                t.m_SellCost = original;
                                costs[index] = t;
                            }
                            m_Originals.Remove(key);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The load the sell cost is set for. The free-space bonus the sell cost must first cancel is the same for every
        /// load, so with much free space a load only slightly below the usual one pays almost nothing (2026-12-16: at the
        /// cap, about half the export trucks of a player's city paid less than meant). The busier the station, the closer
        /// this goes to a small load, so at the cap nearly every truck pays at least the meant cost. A small extra cost
        /// keeps the usual load: priced for a small one, bigger loads would pay far too much at a barely busy station.
        /// </summary>
        internal static float PricedLoad(float usual, float small, float penalty) =>
            usual <= 0f ? kDefaultLoad : small > 0f && small < usual ? math.lerp(usual, small, math.saturate(penalty / kMaxExtraCost)) : usual;

        /// <summary>What the mod has learned about one station, and its state now (main thread).</summary>
        private sealed class StationModel
        {
            public float MinutesPerKm = kDefaultMinutesPerKm;
            public float TripMinutes = kDefaultTripMinutes;
            public float IntakePerHour = kDefaultIntakePerHour;
            public bool IntakeLearned;
            // This game hour so far.
            public int Arrived;
            public double GateSum;
            public int Samples;
            // Now: the forecast and the resulting extra cost.
            public float ExpectedWaitMinutes;
            public int Heading, HeadingExport, AtGate;
            public float ExtraCost;
            // Now: what the queue costs others (prove-it rule: any of these puts the station at the cap). All kinds of trucks
            // for the report; the rule uses the steerable ones (exports, transfers in).
            public int OnHighway, LongStopped, Blocked;
            public int SteerAtGate, SteerOnHighway, SteerLongStopped;
            public bool Spill, SpillOldRule;
            // Last hourly check of what an exporter's route search really sees (game's station term for a usual load).
            public float TermAvg = -1, TermMin = -1;
            public float TermSmallLoad = -1;
            public int GoodsCovered = -1, GoodsReached = -1;
            // Warehouses: kind, trucks heading there by kind now, and this hour's sums for warehouses.csv.
            public bool Warehouse;
            public int HeadingTransferIn, HeadingPickup, HeadingBuying, HeadingOther;
            public int HourSamples, HourGateMax;
            public double HourHeading, HourTransferIn, HourPickup, HourBuying, HourOther, HourGate, HourOnHighway, HourBlocked, HourWait;
        }

        private SimulationSystem m_SimulationSystem;
        private NameSystem m_NameSystem;
        private EntityQuery m_TruckQuery;
        private EntityQuery m_StationQuery;
        private EntityQuery m_ExporterQuery;
        private EntityTypeHandle m_EntityType;
        private ComponentTypeHandle<DeliveryTruck> m_TruckType;
        private ComponentTypeHandle<Target> m_TargetType;
        private ComponentTypeHandle<Owner> m_OwnerType;
        private ComponentTypeHandle<Transform> m_TransformType;
        private ComponentTypeHandle<Moving> m_MovingType;
        private ComponentTypeHandle<PathOwner> m_PathOwnerType;
        private ComponentTypeHandle<CarCurrentLane> m_CurrentLaneType;
        private BufferTypeHandle<PathElement> m_PathElementType;
        private ComponentLookup<Curve> m_CurveData;
        private ComponentLookup<NetCarLane> m_NetCarLaneData;
        private ComponentTypeHandle<Target> m_AnyTargetType;
        private EntityQuery m_CarQuery;
        private NativeParallelHashMap<Entity, Entity> m_WaitLanes;
        private NativeParallelHashMap<Entity, int> m_Blocked;
        private ComponentLookup<CargoTransportStation> m_StationData;
        private ComponentLookup<Transform> m_TransformData;
        private ComponentTypeHandle<PrefabRef> m_PrefabType;
        private ComponentTypeHandle<TransportStation> m_TransportStationType;
        private BufferTypeHandle<TripNeeded> m_TripNeededType;
        private BufferTypeHandle<InstalledUpgrade> m_UpgradeType;
        private ComponentLookup<PrefabRef> m_PrefabData;
        private ComponentLookup<StorageCompanyData> m_StorageData;
        private BufferLookup<TradeCost> m_TradeCostData;
        private BufferLookup<Resources> m_ResourcesData;
        private BufferLookup<InstalledUpgrade> m_UpgradeData;
        private ComponentLookup<StorageLimitData> m_LimitData;
        private ComponentTypeHandle<ResourceExporter> m_ExporterType;
        private EntityQuery m_WarehouseQuery;
        private ComponentLookup<StorageCompany> m_StorageCompanyData;
        private ComponentLookup<PropertyRenter> m_RenterData;
        private bool m_MeasureWarehouses;
        private TimeSystem m_TimeSystem;
        private CargoChoiceSystem m_ChoiceSystem;
        private string m_WarehouseHourRun;
        private readonly HashSet<Entity> m_IsWarehouse = new HashSet<Entity>();
        private readonly Dictionary<Entity, CargoChoiceSystem.WarehouseChoices> m_WarehouseChoices = new Dictionary<Entity, CargoChoiceSystem.WarehouseChoices>();

        private NativeParallelHashMap<Entity, Tracked> m_Tracked;
        private NativeParallelHashMap<Entity, float> m_MinutesPerKm;
        private NativeList<Arrival> m_Arrivals;
        private NativeList<Reached> m_Reached;
        private NativeList<StationInfo> m_Stations;
        private NativeParallelHashMap<CostKey, float> m_Originals;
        private NativeList<Change> m_Changes;
        private NativeArray<float> m_TypicalLoad;
        private NativeArray<double> m_LoadSums;
        private NativeArray<int> m_LoadNumbers;
        private NativeArray<float> m_SmallLoad;
        private NativeArray<int> m_RecentLoads;
        private NativeArray<int> m_RecentLoadsSeen;
        private readonly List<int> m_LoadSort = new List<int>();
        private JobHandle m_SampleJob;
        private JobHandle m_ApplyJob;
        private bool m_HasSample;
        private JobHandle m_LoadJob;
        private uint m_LastFull;
        private bool m_Watching;
        private bool m_WasOn;
        private bool m_Price;
        private uint m_HourStart;

        private readonly Dictionary<Entity, StationModel> m_Models = new Dictionary<Entity, StationModel>();
        /// <summary>Stations with an extra cost now, and what they store.</summary>
        private readonly Dictionary<Entity, (float penalty, Resource stored)> m_Share = new Dictionary<Entity, (float, Resource)>();
        private readonly List<Change> m_Pending = new List<Change>();

        /// <summary>Main thread, for the cargo report: the extra cost on this station now (0 = none).</summary>
        internal static float SharePenalty(Entity station) =>
            s_Instance != null && s_Instance.m_Share.TryGetValue(station, out (float penalty, Resource stored) s) ? s.penalty : 0f;

        /// <summary>Main thread, for the cargo report: expected wait (minutes) for a truck chosen now, learned intake per
        /// hour (-1 = not learned yet) and minutes per straight km.</summary>
        internal static bool TryGetForecast(Entity station, out float waitMinutes, out float intakePerHour, out float minutesPerKm)
        {
            waitMinutes = -1; intakePerHour = -1; minutesPerKm = -1;
            if (s_Instance == null || !s_Instance.m_WasOn || !s_Instance.m_Models.TryGetValue(station, out StationModel m)) return false;
            waitMinutes = m.ExpectedWaitMinutes;
            intakePerHour = m.IntakeLearned ? m.IntakePerHour : -1;
            minutesPerKm = m.MinutesPerKm;
            return true;
        }
        private static CargoSharingSystem s_Instance;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => kHoldInterval;

        protected override void OnCreate()
        {
            base.OnCreate();
            s_Instance = this;
            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_NameSystem = World.GetOrCreateSystemManaged<NameSystem>();
            m_TruckQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<DeliveryTruck>(), ComponentType.ReadOnly<Target>(), ComponentType.ReadOnly<Transform>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Objects.Unspawned>() },
            });
            m_StationQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CargoTransportStation>(), ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<TradeCost>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_ExporterQuery = GetEntityQuery(ComponentType.ReadOnly<ResourceExporter>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            // Warehouses: storage companies renting a building (not cargo stations, not outside connections).
            m_WarehouseQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<TradeCost>(), ComponentType.ReadOnly<PropertyRenter>() },
                None = new[] { ComponentType.ReadOnly<CargoTransportStation>(), ComponentType.ReadOnly<OutsideConnection>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_TimeSystem = World.GetOrCreateSystemManaged<TimeSystem>();
            m_ChoiceSystem = World.GetOrCreateSystemManaged<CargoChoiceSystem>();
            m_EntityType = GetEntityTypeHandle();
            m_TruckType = GetComponentTypeHandle<DeliveryTruck>(true);
            m_TargetType = GetComponentTypeHandle<Target>(true);
            m_OwnerType = GetComponentTypeHandle<Owner>(true);
            m_TransformType = GetComponentTypeHandle<Transform>(true);
            m_MovingType = GetComponentTypeHandle<Moving>(true);
            m_PathOwnerType = GetComponentTypeHandle<PathOwner>(true);
            m_CurrentLaneType = GetComponentTypeHandle<CarCurrentLane>(true);
            m_PathElementType = GetBufferTypeHandle<PathElement>(true);
            m_CurveData = GetComponentLookup<Curve>(true);
            m_NetCarLaneData = GetComponentLookup<NetCarLane>(true);
            m_AnyTargetType = GetComponentTypeHandle<Target>(true);
            m_CarQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>(), ComponentType.ReadOnly<CarCurrentLane>(), ComponentType.ReadOnly<Moving>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Objects.Unspawned>() },
            });
            m_WaitLanes = new NativeParallelHashMap<Entity, Entity>(512, Allocator.Persistent);
            m_Blocked = new NativeParallelHashMap<Entity, int>(32, Allocator.Persistent);
            m_StationData = GetComponentLookup<CargoTransportStation>(true);
            m_TransformData = GetComponentLookup<Transform>(true);
            m_PrefabType = GetComponentTypeHandle<PrefabRef>(true);
            m_TransportStationType = GetComponentTypeHandle<TransportStation>(true);
            m_TripNeededType = GetBufferTypeHandle<TripNeeded>(true);
            m_UpgradeType = GetBufferTypeHandle<InstalledUpgrade>(true);
            m_PrefabData = GetComponentLookup<PrefabRef>(true);
            m_StorageData = GetComponentLookup<StorageCompanyData>(true);
            m_TradeCostData = GetBufferLookup<TradeCost>(false);
            m_ResourcesData = GetBufferLookup<Resources>(true);
            m_UpgradeData = GetBufferLookup<InstalledUpgrade>(true);
            m_LimitData = GetComponentLookup<StorageLimitData>(true);
            m_ExporterType = GetComponentTypeHandle<ResourceExporter>(true);
            m_StorageCompanyData = GetComponentLookup<StorageCompany>(true);
            m_RenterData = GetComponentLookup<PropertyRenter>(true);
            m_Tracked = new NativeParallelHashMap<Entity, Tracked>(4096, Allocator.Persistent);
            m_MinutesPerKm = new NativeParallelHashMap<Entity, float>(32, Allocator.Persistent);
            m_Arrivals = new NativeList<Arrival>(2048, Allocator.Persistent);
            m_Reached = new NativeList<Reached>(256, Allocator.Persistent);
            m_Stations = new NativeList<StationInfo>(32, Allocator.Persistent);
            m_Originals = new NativeParallelHashMap<CostKey, float>(256, Allocator.Persistent);
            m_Changes = new NativeList<Change>(32, Allocator.Persistent);
            m_TypicalLoad = new NativeArray<float>(64, Allocator.Persistent);
            m_LoadSums = new NativeArray<double>(64, Allocator.Persistent);
            m_LoadNumbers = new NativeArray<int>(64, Allocator.Persistent);
            m_SmallLoad = new NativeArray<float>(64, Allocator.Persistent);
            m_RecentLoads = new NativeArray<int>(64 * kLoadHistory, Allocator.Persistent);
            m_RecentLoadsSeen = new NativeArray<int>(64, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            // On shutdown the world may already be half gone; the values only matter in a save, and PreSerialize covers those.
            try { RestoreAllNow("the mod is unloading"); }
            catch (Exception e) { Logger.Warn($"Cargo sharing: could not put values back on unload: {e.Message}"); }
            m_SampleJob.Complete();
            m_ApplyJob.Complete();
            m_LoadJob.Complete();
            m_Tracked.Dispose();
            m_WaitLanes.Dispose();
            m_Blocked.Dispose();
            m_MinutesPerKm.Dispose();
            m_Arrivals.Dispose();
            m_Reached.Dispose();
            m_Stations.Dispose();
            m_Originals.Dispose();
            m_Changes.Dispose();
            m_TypicalLoad.Dispose();
            m_LoadSums.Dispose();
            m_LoadNumbers.Dispose();
            m_SmallLoad.Dispose();
            m_RecentLoads.Dispose();
            m_RecentLoadsSeen.Dispose();
            if (s_Instance == this) s_Instance = null;
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            // The values in the old city no longer matter (and saves never hold changed values): start clean.
            m_SampleJob.Complete();
            m_ApplyJob.Complete();
            m_LoadJob.Complete();
            m_Tracked.Clear();
            m_WaitLanes.Clear();
            m_Blocked.Clear();
            m_MinutesPerKm.Clear();
            m_Arrivals.Clear();
            m_Reached.Clear();
            m_Stations.Clear();
            m_Originals.Clear();
            m_Share.Clear();
            m_Pending.Clear();
            m_Models.Clear();
            for (int i = 0; i < 64; i++) { m_TypicalLoad[i] = 0f; m_LoadSums[i] = 0; m_LoadNumbers[i] = 0; m_SmallLoad[i] = 0f; m_RecentLoadsSeen[i] = 0; }
            m_IsWarehouse.Clear();
            m_WarehouseChoices.Clear();
            m_WarehouseHourRun = null;
            m_HasSample = false;
            m_Watching = false;
        }

        /// <summary>Before every save (also autosaves): put the original sell costs back so a save never holds the changed
        /// values. The next update applies the same extra costs again.</summary>
        public void PreSerialize(Context context)
        {
            RestoreAllNow(null);
        }

        protected override void OnUpdate()
        {
            LiveTrafficSettings settings = Mod.Settings;
            bool live = settings != null && settings.IsActive;
            bool price = live && settings.CargoShareTrucks;
            // Warehouses are measured (never priced) with the Statistics panel on, for warehouses.csv.
            bool measureWarehouses = live && settings.ShowStatistics;
            bool on = price || measureWarehouses;
            if (price != m_Price)
            {
                if (!price && (m_Share.Count > 0 || !m_Originals.IsEmpty)) RestoreAllNow("truck sharing is off");
                if (price) Logger.Info("Cargo sharing on: each cargo station's expected wait is added to its cost in the export choice (soft booking).");
                m_Price = price;
            }
            m_MeasureWarehouses = measureWarehouses;
            if (on != m_WasOn)
            {
                m_WasOn = on;
                m_HasSample = false;
                m_Watching = false;
                m_Tracked.Clear();
            }
            if (!on) return;

            uint frame = m_SimulationSystem.frameIndex;
            // In between the full checks: only put the held costs back and note the export loads.
            bool full = !m_HasSample || frame - m_LastFull >= kInterval;
            m_ApplyJob.Complete();
            if (full)
            {
                m_SampleJob.Complete();
                m_LoadJob.Complete();
                m_LastFull = frame;
            }
            if (full && m_HasSample)
            {
                UpdateTypicalLoads();
                Learn(frame);
                Decide();
            }

            // Hold the extra costs (the game moves sell costs towards real costs after each delivery) and apply resets.
            m_Changes.Clear();
            foreach (Change c in m_Pending) m_Changes.Add(c);
            m_Pending.Clear();
            foreach (KeyValuePair<Entity, (float penalty, Resource stored)> p in m_Share)
            {
                if (EntityManager.Exists(p.Key)) m_Changes.Add(new Change { m_Station = p.Key, m_Stored = p.Value.stored, m_Penalty = p.Value.penalty });
            }
            m_TradeCostData.Update(this);
            m_ResourcesData.Update(this);
            m_UpgradeData.Update(this);
            m_LimitData.Update(this);
            m_PrefabData.Update(this);
            JobHandle handle = Dependency;
            if (m_Changes.Length > 0)
            {
                handle = new ApplyJob
                {
                    m_Changes = m_Changes.AsArray(), m_TradeCosts = m_TradeCostData, m_Originals = m_Originals,
                    m_ResourcesData = m_ResourcesData, m_UpgradeData = m_UpgradeData, m_PrefabData = m_PrefabData,
                    m_LimitData = m_LimitData, m_TypicalLoad = m_TypicalLoad, m_SmallLoad = m_SmallLoad,
                }.Schedule(handle);
                m_ApplyJob = handle;
            }

            // An export waits at least 16 frames for its route, so this sees every one (some twice).
            m_ExporterType.Update(this);
            handle = new SampleLoadsJob
            {
                m_ExporterType = m_ExporterType, m_Sums = m_LoadSums, m_Numbers = m_LoadNumbers,
                m_Recent = m_RecentLoads, m_RecentSeen = m_RecentLoadsSeen,
            }.Schedule(m_ExporterQuery, JobHandle.CombineDependencies(handle, m_LoadJob));
            m_LoadJob = handle;
            if (!full)
            {
                Dependency = handle;
                return;
            }

            // Next sample. Minutes per km for the arrival estimates, from what was learned so far.
            m_MinutesPerKm.Clear();
            foreach (KeyValuePair<Entity, StationModel> m in m_Models) m_MinutesPerKm[m.Key] = m.Value.MinutesPerKm;
            m_Arrivals.Clear();
            m_Reached.Clear();
            m_Stations.Clear();
            m_EntityType.Update(this);
            m_TruckType.Update(this);
            m_TargetType.Update(this);
            m_OwnerType.Update(this);
            m_TransformType.Update(this);
            m_MovingType.Update(this);
            m_PathOwnerType.Update(this);
            m_CurrentLaneType.Update(this);
            m_PathElementType.Update(this);
            m_CurveData.Update(this);
            m_NetCarLaneData.Update(this);
            m_AnyTargetType.Update(this);
            m_StationData.Update(this);
            m_TransformData.Update(this);
            m_PrefabType.Update(this);
            m_TransportStationType.Update(this);
            m_TripNeededType.Update(this);
            m_UpgradeType.Update(this);
            m_StorageData.Update(this);
            m_StorageCompanyData.Update(this);
            m_RenterData.Update(this);
            handle = new SampleTrucksJob
            {
                m_EntityType = m_EntityType, m_TruckType = m_TruckType, m_TargetType = m_TargetType, m_OwnerType = m_OwnerType,
                m_TransformType = m_TransformType, m_MovingType = m_MovingType, m_PathOwnerType = m_PathOwnerType,
                m_CurrentLaneType = m_CurrentLaneType, m_PathElementType = m_PathElementType, m_CurveData = m_CurveData,
                m_NetCarLaneData = m_NetCarLaneData, m_StationData = m_StationData,
                m_TransformData = m_TransformData, m_StorageCompanyData = m_StorageCompanyData, m_RenterData = m_RenterData,
                m_Warehouses = m_MeasureWarehouses, m_MinutesPerKm = m_MinutesPerKm, m_Tracked = m_Tracked,
                m_Arrivals = m_Arrivals, m_Frame = frame, m_FirstSample = !m_Watching,
            }.Schedule(m_TruckQuery, handle);
            handle = new FinishJob { m_Tracked = m_Tracked, m_Reached = m_Reached, m_Frame = frame }.Schedule(handle);
            m_Blocked.Clear();
            handle = new WaitLanesJob { m_Arrivals = m_Arrivals, m_WaitLanes = m_WaitLanes }.Schedule(handle);
            handle = new BlockedJob
            {
                m_CurrentLaneType = m_CurrentLaneType, m_MovingType = m_MovingType, m_TargetType = m_AnyTargetType,
                m_WaitLanes = m_WaitLanes, m_Blocked = m_Blocked,
            }.Schedule(m_CarQuery, handle);
            handle = new SampleStationsJob
            {
                m_EntityType = m_EntityType, m_PrefabType = m_PrefabType, m_TransportStationType = m_TransportStationType,
                m_TripNeededType = m_TripNeededType, m_UpgradeType = m_UpgradeType, m_PrefabData = m_PrefabData,
                m_StorageData = m_StorageData, m_Stations = m_Stations, m_Warehouse = false,
            }.Schedule(m_StationQuery, handle);
            if (m_MeasureWarehouses)
            {
                handle = new SampleStationsJob
                {
                    m_EntityType = m_EntityType, m_PrefabType = m_PrefabType, m_TransportStationType = m_TransportStationType,
                    m_TripNeededType = m_TripNeededType, m_UpgradeType = m_UpgradeType, m_PrefabData = m_PrefabData,
                    m_StorageData = m_StorageData, m_Stations = m_Stations, m_Warehouse = true,
                }.Schedule(m_WarehouseQuery, handle);
            }
            m_SampleJob = handle;
            Dependency = handle;
            m_HasSample = true;
            m_Watching = true;
        }

        private StationModel Model(Entity station)
        {
            if (!m_Models.TryGetValue(station, out StationModel m)) m_Models[station] = m = new StationModel();
            return m;
        }

        /// <summary>Usual export load per resource: slow average of the loads exporters asked for since the last check.
        /// Small load: only 1 in 10 of the recent loads is smaller, but at least 3/4 of the middle one, so a few tiny
        /// loads can't push the price of all others up.</summary>
        private void UpdateTypicalLoads()
        {
            for (int i = 0; i < 64; i++)
            {
                if (m_LoadNumbers[i] == 0) continue;
                float avg = (float)(m_LoadSums[i] / m_LoadNumbers[i]);
                m_TypicalLoad[i] = m_TypicalLoad[i] <= 0f ? avg : 0.9f * m_TypicalLoad[i] + 0.1f * avg;
                m_LoadSums[i] = 0;
                m_LoadNumbers[i] = 0;
                int seen = Math.Min(kLoadHistory, m_RecentLoadsSeen[i]);
                if (seen < kLoadHistoryMin) continue;   // too few yet: the usual load is used
                m_LoadSort.Clear();
                for (int k = 0; k < seen; k++) m_LoadSort.Add(m_RecentLoads[i * kLoadHistory + k]);
                m_LoadSort.Sort();
                m_SmallLoad[i] = Math.Max(m_LoadSort[seen / 10], 0.75f * m_LoadSort[seen / 2]);
            }
        }

        /// <summary>Learn per station from the trucks that got there: minutes per straight km, usual trip time, and (once
        /// per game hour) the intake: arrivals in an hour when the gate was busy = what the gate can take in.</summary>
        private void Learn(uint frame)
        {
            for (int i = 0; i < m_Reached.Length; i++)
            {
                Reached r = m_Reached[i];
                StationModel m = Model(r.m_Station);
                m.Arrived++;
                if (r.m_Minutes <= 0f) continue;
                m.TripMinutes = 0.95f * m.TripMinutes + 0.05f * r.m_Minutes;
                if (r.m_Km >= 0.3f) m.MinutesPerKm = 0.95f * m.MinutesPerKm + 0.05f * math.clamp(r.m_Minutes / r.m_Km, 5f, 300f);
            }
            foreach (StationModel m in m_Models.Values)
            {
                m.GateSum += m.AtGate;
                m.Samples++;
            }

            if (m_HourStart == 0) m_HourStart = frame;
            if (frame - m_HourStart < kFramesPerHour) return;
            float hours = (float)((frame - m_HourStart) / (double)kFramesPerHour);
            m_HourStart = frame;
            WriteWarehouseHour(hours);
            foreach (KeyValuePair<Entity, StationModel> p in m_Models)
            {
                StationModel m = p.Value;
                float perHour = m.Arrived / math.max(0.5f, hours);
                bool busy = m.Samples > 0 && m.GateSum / m.Samples >= kBusyGate;
                if (busy)
                {
                    // Arrivals while trucks waited at the gate = what it takes in. It may fall only slowly: trucks can wait
                    // because of ordinary traffic around the station, or few came because the cost sent them elsewhere.
                    float learned = m.IntakeLearned ? 0.7f * m.IntakePerHour + 0.3f * perHour : perHour;
                    m.IntakePerHour = m.IntakeLearned ? Math.Max(learned, (1f - kIntakeMaxDropPerHour) * m.IntakePerHour) : learned;
                    m.IntakeLearned = true;
                }
                else if (perHour > m.IntakePerHour)
                {
                    // It took in more than we thought without a queue: at least that much.
                    m.IntakePerHour = perHour;
                }
                m.IntakePerHour = math.max(m.IntakePerHour, 5f);
                m.Arrived = 0;
                m.GateSum = 0;
                m.Samples = 0;
            }
            CheckLever();
        }

        /// <summary>
        /// Once per game hour: the station term the game's export search really computes now, for a usual load of each
        /// good the station stores (<c>max(0, -2000 x free share + sell cost x load x 0.01)</c>, from the live sell
        /// costs and stock), against the extra cost the mod means to hold. Shows whether the extra cost reaches the
        /// export choice (2026-12-05: extra cost 23-37 at the International Airport moved no exporters).
        /// </summary>
        private void CheckLever()
        {
            EntityManager.CompleteDependencyBeforeRO<TradeCost>();
            EntityManager.CompleteDependencyBeforeRO<Resources>();
            m_PrefabData.Update(this);
            m_LimitData.Update(this);
            m_UpgradeData.Update(this);
            for (int i = 0; i < m_Stations.Length; i++)
            {
                if (m_Stations[i].m_Warehouse) continue;   // warehouses: checked in warehouses.csv (transfer term)
                Entity station = m_Stations[i].m_Station;
                Resource stored = m_Stations[i].m_Stored;
                if (!EntityManager.Exists(station) || !EntityManager.HasBuffer<TradeCost>(station) || !EntityManager.HasBuffer<Resources>(station)) continue;
                StationModel m = Model(station);
                DynamicBuffer<TradeCost> costs = EntityManager.GetBuffer<TradeCost>(station, true);
                DynamicBuffer<Resources> stock = EntityManager.GetBuffer<Resources>(station, true);
                long limit = 0;
                if (m_PrefabData.TryGetComponent(station, out PrefabRef prefab) && m_LimitData.TryGetComponent(prefab.m_Prefab, out StorageLimitData limitData))
                {
                    if (m_UpgradeData.TryGetBuffer(station, out DynamicBuffer<InstalledUpgrade> upgrades))
                    {
                        UpgradeUtils.CombineStats(ref limitData, upgrades, ref m_PrefabData, ref m_LimitData);
                    }
                    limit = limitData.m_Limit;
                }
                float penalty = m_Share.TryGetValue(station, out (float penalty, Resource stored) sh) ? sh.penalty : 0f;
                int covered = 0, reached = 0, storedCount = 0;
                float sum = 0f, min = float.MaxValue, smallSum = 0f;
                for (int bit = 0; bit < 64; bit++)
                {
                    Resource r = (Resource)(1UL << bit);
                    if ((stored & r) == Resource.NoResource) continue;
                    storedCount++;
                    float load = m_TypicalLoad[bit];
                    if (load <= 0f) continue;
                    covered++;
                    // As the game: free share of the whole limit (0.01 when the limit is unknown).
                    float free = limit > 0 ? (float)(limit - EconomyUtils.GetResources(r, stock)) / Math.Max(1L, limit) : 0.01f;
                    float sell = EconomyUtils.GetTradeCost(r, costs).m_SellCost;
                    float term = Math.Max(0f, -kFullnessWeight * free + sell * load * 0.01f);
                    sum += term;
                    float small = m_SmallLoad[bit] > 0f ? m_SmallLoad[bit] : load;
                    smallSum += Math.Max(0f, -kFullnessWeight * free + sell * small * 0.01f);
                    min = Math.Min(min, term);
                    if (penalty > 0f && term >= 0.5f * penalty) reached++;
                }
                m.GoodsCovered = covered;
                m.GoodsReached = penalty > 0f ? reached : -1;
                m.TermAvg = covered > 0 ? sum / covered : -1f;
                m.TermMin = covered > 0 ? min : -1f;
                m.TermSmallLoad = covered > 0 ? smallSum / covered : -1f;
                if (penalty > 0f || m.AtGate >= kBusyGate)
                {
                    Logger.Info(string.Format(CultureInfo.InvariantCulture,
                        "Cargo sharing check: {0}: extra cost meant {1:0.0}; the export search sees a station term of {2:0.0} on average " +
                        "(lowest {3:0.0}; {11:0.0} for small loads) over {4} of {5} goods with a usual load; {6} of them at least half the meant cost; " +
                        "waiting to get in {7} (on a highway {8}), others stopped on their lanes {9}, not moved 30+ min {10}.",
                        Describe(station), penalty, m.TermAvg, m.TermMin, covered, storedCount, penalty > 0f ? reached.ToString(CultureInfo.InvariantCulture) : "n/a",
                        m.AtGate, m.OnHighway, m.Blocked, m.LongStopped, m.TermSmallLoad));
                }
            }
        }

        internal struct Priced
        {
            public float m_Penalty;
            public Resource m_Stored;
        }

        /// <summary>Main thread, for the choice measurement: the extra cost held at each station now, for which goods, and
        /// the loads it is priced for.</summary>
        internal static void CopyPricing(NativeParallelHashMap<Entity, Priced> into, NativeArray<float> usual, NativeArray<float> small)
        {
            into.Clear();
            if (s_Instance == null) return;
            foreach (KeyValuePair<Entity, (float penalty, Resource stored)> p in s_Instance.m_Share)
            {
                into[p.Key] = new Priced { m_Penalty = p.Value.penalty, m_Stored = p.Value.stored };
            }
            usual.CopyFrom(s_Instance.m_TypicalLoad);
            small.CopyFrom(s_Instance.m_SmallLoad);
        }

        /// <summary>Main thread, for the cargo report: what the station's queue costs others now and the last hourly
        /// check of the station term the export search sees.</summary>
        internal static bool TryGetPressure(Entity station, out int onHighway, out int blocked, out int longStopped, out bool spill,
            out float termAvg, out float termMin, out float termSmallLoad, out int goodsCovered, out int goodsReached,
            out int steerWaiting, out bool spillOldRule)
        {
            onHighway = blocked = longStopped = goodsCovered = goodsReached = steerWaiting = -1;
            spill = spillOldRule = false;
            termAvg = termMin = termSmallLoad = -1f;
            if (s_Instance == null || !s_Instance.m_WasOn || !s_Instance.m_Models.TryGetValue(station, out StationModel m)) return false;
            onHighway = m.OnHighway; blocked = m.Blocked; longStopped = m.LongStopped; spill = m.Spill;
            steerWaiting = m.SteerAtGate; spillOldRule = m.SpillOldRule;
            termAvg = m.TermAvg; termMin = m.TermMin; termSmallLoad = m.TermSmallLoad; goodsCovered = m.GoodsCovered; goodsReached = m.GoodsReached;
            return true;
        }

        /// <summary>Forecast each station's queue and give it an extra cost equal to the expected wait (priced as driving
        /// time) for a truck chosen now.</summary>
        private void Decide()
        {
            var stations = new List<StationInfo>();
            for (int i = 0; i < m_Stations.Length; i++) stations.Add(m_Stations[i]);
            var slots = new Dictionary<Entity, float[]>();
            foreach (StationModel m in m_Models.Values)
            {
                m.Heading = 0; m.HeadingExport = 0; m.AtGate = 0; m.OnHighway = 0; m.LongStopped = 0; m.Blocked = 0;
                m.SteerAtGate = 0; m.SteerOnHighway = 0; m.SteerLongStopped = 0;
                m.HeadingTransferIn = 0; m.HeadingPickup = 0; m.HeadingBuying = 0; m.HeadingOther = 0;
            }
            for (int i = 0; i < m_Arrivals.Length; i++)
            {
                Arrival a = m_Arrivals[i];
                StationModel m = Model(a.m_Station);
                m.Heading++;
                if (a.m_Export) m.HeadingExport++;
                if (a.m_Kind == 1) m.HeadingTransferIn++;
                else if (a.m_Kind == 2) m.HeadingPickup++;
                else if (a.m_Kind == 3) m.HeadingBuying++;
                else m.HeadingOther++;
                if (a.m_AtGate) m.AtGate++;
                if (a.m_OnHighway) m.OnHighway++;
                if (a.m_LongStopped) m.LongStopped++;
                if (a.m_Kind <= 1)
                {
                    if (a.m_AtGate) m.SteerAtGate++;
                    if (a.m_OnHighway) m.SteerOnHighway++;
                    if (a.m_LongStopped) m.SteerLongStopped++;
                }
                if (!slots.TryGetValue(a.m_Station, out float[] s)) slots[a.m_Station] = s = new float[kSlots];
                s[Math.Min(kSlots - 1, (int)(a.m_Minutes / kSlotMinutes))] += 1f;
            }

            using (NativeKeyValueArrays<Entity, int> kv = m_Blocked.GetKeyValueArrays(Allocator.Temp))
            {
                for (int i = 0; i < kv.Length; i++) Model(kv.Keys[i]).Blocked = kv.Values[i];
            }

            int active = stations.Count(s => !s.m_Warehouse && s.m_OpenByGame && Model(s.m_Station).HeadingExport >= kActiveHeadingMin);
            foreach (StationInfo s in stations)
            {
                StationModel m = Model(s.m_Station);
                if (s.m_Warehouse && !m.Warehouse)
                {
                    m.Warehouse = true;
                    m_IsWarehouse.Add(s.m_Station);
                    if (!m.IntakeLearned && m.IntakePerHour == kDefaultIntakePerHour) m.IntakePerHour = kDefaultWarehouseIntakePerHour;
                }
                // Play the queue forward: in each slot, arrivals join and the gate takes in its share of the hour.
                float perSlot = m.IntakePerHour * kSlotMinutes / 60f;
                int slot = Math.Min(kSlots - 1, (int)(m.TripMinutes / kSlotMinutes));
                float queue = 0f, queueAtSlot = 0f;
                if (slots.TryGetValue(s.m_Station, out float[] arrivals))
                {
                    for (int k = 0; k <= slot; k++) queue = Math.Max(0f, queue + arrivals[k] - perSlot);
                }
                queueAtSlot = queue;
                // The forecast only knows trucks already on their way, so it lets a standing queue drain even when new
                // trucks keep it standing (Briar Rose 2026-12-05: 30-45 trucks waiting for hours). The queue there now
                // is the floor: a truck chosen now is assumed to find at least today's wait.
                float waitNow = m.AtGate / m.IntakePerHour * 60f;
                m.ExpectedWaitMinutes = Math.Max(queueAtSlot / m.IntakePerHour * 60f, waitNow);

                // Stations only, while at least two take exports. Warehouses are measured, never priced.
                bool counts = !s.m_Warehouse && m_Price && active >= 2 && s.m_OpenByGame && m.HeadingExport >= kActiveHeadingMin;
                bool spillBefore = m.Spill;
                m.SpillOldRule = m.OnHighway >= kSpillOnHighway || m.Blocked >= kBlockedOthers || m.LongStopped >= kSpillLongStopped;
                m.Spill = m.SteerOnHighway >= kSpillOnHighway || m.SteerLongStopped >= kSpillLongStopped ||
                          (m.Blocked >= kBlockedOthers && m.SteerAtGate >= kSpillSteerable && m.SteerAtGate * kBlockedPerSteerable >= m.Blocked);
                float target = !counts ? 0f : m.Spill ? kMaxExtraCost : Math.Min(kMaxExtraCost, kCostPerWaitMinute * m.ExpectedWaitMinutes);
                if (counts && m.Spill && !spillBefore)
                {
                    Logger.Info(string.Format(CultureInfo.InvariantCulture,
                        "Cargo sharing: {0}'s queue blocks others: {1} export/transfer trucks waiting to get in ({2} on a highway, {3} not moved " +
                        "for 30+ min; all trucks: {4} waiting, {5} on a highway), {6} other vehicles stopped on their lanes; extra cost goes to the cap ({7:0}).",
                        Describe(s.m_Station), m.SteerAtGate, m.SteerOnHighway, m.SteerLongStopped, m.AtGate, m.OnHighway, m.Blocked, kMaxExtraCost));
                }
                float before = m_Share.TryGetValue(s.m_Station, out (float penalty, Resource stored) had) ? had.penalty : 0f;
                float now = before + kSmoothing * (target - before);
                m.ExtraCost = now >= kMinExtraCost ? now : 0f;
                if (m.Warehouse)
                {
                    m.HourSamples++;
                    m.HourHeading += m.Heading; m.HourTransferIn += m.HeadingTransferIn; m.HourPickup += m.HeadingPickup;
                    m.HourBuying += m.HeadingBuying; m.HourOther += m.HeadingOther; m.HourGate += m.AtGate;
                    m.HourGateMax = Math.Max(m.HourGateMax, m.AtGate);
                    m.HourOnHighway += m.OnHighway; m.HourBlocked += m.Blocked;
                    m.HourWait += m.ExpectedWaitMinutes;
                }
                if (now < kMinExtraCost)
                {
                    if (before > 0f)
                    {
                        m_Share.Remove(s.m_Station);
                        m_Pending.Add(new Change { m_Station = s.m_Station, m_Stored = had.stored, m_Penalty = 0f });
                        Logger.Info(string.Format(CultureInfo.InvariantCulture,
                            "Cargo sharing: {0} back to normal: expected wait {1:0} min ({2} trucks on their way, intake {3:0}/h{4}).",
                            Describe(s.m_Station), m.ExpectedWaitMinutes, m.Heading, m.IntakePerHour, m.IntakeLearned ? "" : " (not learned yet)"));
                    }
                    continue;
                }
                if (before <= 0f)
                {
                    Logger.Info(string.Format(CultureInfo.InvariantCulture,
                        "Cargo sharing: {0} gets busy: a truck sent now would wait ~{1:0} min when it arrives in ~{2:0} min " +
                        "({3} trucks on their way, {4} waiting to get in, intake {5:0}/h{6}, {7:0} min per km); extra cost starts at {8:0.0} (target {9:0.0}).",
                        Describe(s.m_Station), m.ExpectedWaitMinutes, m.TripMinutes, m.Heading, m.AtGate, m.IntakePerHour,
                        m.IntakeLearned ? "" : " not learned yet", m.MinutesPerKm, now, target));
                }
                m_Share[s.m_Station] = (now, s.m_Stored);
            }
        }

        /// <summary>Main thread, now: put every original sell cost back (before a save, or when switched off).</summary>
        private void RestoreAllNow(string why)
        {
            m_SampleJob.Complete();
            m_ApplyJob.Complete();
            if (m_Originals.IsEmpty)
            {
                if (why != null) m_Share.Clear();
                return;
            }
            // Writing the buffers here waits for the game's jobs that read them.
            EntityManager.CompleteDependencyBeforeRW<TradeCost>();
            using (NativeKeyValueArrays<CostKey, float> kv = m_Originals.GetKeyValueArrays(Allocator.Temp))
            {
                for (int i = 0; i < kv.Length; i++)
                {
                    Entity station = kv.Keys[i].m_Station;
                    if (!EntityManager.Exists(station) || !EntityManager.HasBuffer<TradeCost>(station)) continue;
                    DynamicBuffer<TradeCost> costs = EntityManager.GetBuffer<TradeCost>(station);
                    for (int k = 0; k < costs.Length; k++)
                    {
                        if (costs[k].m_Resource != kv.Keys[i].m_Resource) continue;
                        TradeCost t = costs[k];
                        t.m_SellCost = kv.Values[i];
                        costs[k] = t;
                    }
                }
            }
            m_Originals.Clear();
            if (why != null)
            {
                Logger.Info($"Cargo sharing: put the original values back on {m_Share.Count} stations ({why}).");
                m_Share.Clear();
            }
        }

        private string Describe(Entity e)
        {
            // A warehouse is a company renting a building: its position (and maybe name) is the building's.
            Entity at = e;
            if (!EntityManager.HasComponent<Transform>(e) && EntityManager.HasComponent<PropertyRenter>(e)) at = EntityManager.GetComponentData<PropertyRenter>(e).m_Property;
            string name = TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(e)) ?? "";
            if (name.Length == 0 && at != e && EntityManager.Exists(at)) name = TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(at)) ?? "";
            string where = EntityManager.Exists(at) && EntityManager.HasComponent<Transform>(at)
                ? string.Format(CultureInfo.InvariantCulture, " at x {0:0}, z {1:0}", EntityManager.GetComponentData<Transform>(at).m_Position.x, EntityManager.GetComponentData<Transform>(at).m_Position.z)
                : "";
            return $"{(m_IsWarehouse.Contains(e) ? "warehouse " : "")}{name} [{e.Index}:{e.Version}]{where}";
        }

        private static string WarehousePath => Path.Combine(TrafficReportStore.Directory_, "warehouses.csv");
        private const long kMaxWarehouseFileBytes = 50L * 1024 * 1024;

        internal const string WarehouseHeader =
            "RealTime,GameTime,RunId,WarehouseId,Warehouse,X,Z,GoodsStored,FullPct,Samples," +
            "HeadingAvg,HeadingTransferInAvg,HeadingPickupAvg,HeadingBuyingAvg,HeadingOtherAvg," +
            "WaitingAvg,WaitingMax,OnHighwayAvg,OthersBlockedAvg,ArrivalsPerHour,IntakePerHour,ExpectedWaitMin," +
            "TransfersInChosen,PickupsChosen,TransfersOutChosen,ReceivesChosen";

        /// <summary>
        /// Once per game hour, with the Statistics panel on: one row per warehouse that had trucks heading there or
        /// transfer choices. Its fill as the transfer choice counts it, and both sides of the flow (trucks heading there by
        /// kind; transfers chosen into / out of it, by others and by itself). The first hour of a run and hours where the run changed are not written.
        /// </summary>
        private void WriteWarehouseHour(float hours)
        {
            LiveTrafficSettings settings = Mod.Settings;
            bool record = m_MeasureWarehouses && settings != null && settings.ShowStatistics;
            m_WarehouseChoices.Clear();
            if (m_ChoiceSystem != null) m_ChoiceSystem.HarvestWarehouses(m_WarehouseChoices);
            string runId = TrafficReportStore.CurrentRunId ?? "";
            bool sameRun = m_WarehouseHourRun == runId;
            m_WarehouseHourRun = runId;
            var lines = new List<string>();
            if (record && sameRun)
            {
                EntityManager.CompleteDependencyBeforeRO<TradeCost>();
                EntityManager.CompleteDependencyBeforeRO<Resources>();
                var stored = new Dictionary<Entity, Resource>();
                for (int i = 0; i < m_Stations.Length; i++) if (m_Stations[i].m_Warehouse) stored[m_Stations[i].m_Station] = m_Stations[i].m_Stored;
                string real = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                string game = m_TimeSystem.GetCurrentDateTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                foreach (KeyValuePair<Entity, StationModel> p in m_Models)
                {
                    StationModel m = p.Value;
                    Entity e = p.Key;
                    if (!m.Warehouse || m.HourSamples == 0 || !EntityManager.Exists(e)) continue;
                    m_WarehouseChoices.TryGetValue(e, out CargoChoiceSystem.WarehouseChoices ch);
                    bool any = m.HourHeading > 0 || m.Arrived > 0 || ch.m_InChosen + ch.m_PickupChosen + ch.m_OutChosen + ch.m_ReceiveChosen > 0;
                    if (!any) continue;
                    double n = m.HourSamples;
                    stored.TryGetValue(e, out Resource goods);
                    Entity at = EntityManager.HasComponent<PropertyRenter>(e) ? EntityManager.GetComponentData<PropertyRenter>(e).m_Property : Entity.Null;
                    float x = 0f, z = 0f;
                    if (at != Entity.Null && EntityManager.Exists(at) && EntityManager.HasComponent<Transform>(at))
                    {
                        Transform tr = EntityManager.GetComponentData<Transform>(at);
                        x = tr.m_Position.x; z = tr.m_Position.z;
                    }
                    string name = TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(e)) ?? "";
                    if (name.Length == 0 && at != Entity.Null && EntityManager.Exists(at)) name = TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(at)) ?? "";
                    lines.Add(string.Join(",", new[]
                    {
                        real, game, runId, $"{e.Index}:{e.Version}", Csv(name),
                        x.ToString("F0", CultureInfo.InvariantCulture), z.ToString("F0", CultureInfo.InvariantCulture), CountGoods(goods).ToString(CultureInfo.InvariantCulture), N(FullPct(e, at, goods), 0), m.HourSamples.ToString(CultureInfo.InvariantCulture),
                        N(m.HourHeading / n, 1), N(m.HourTransferIn / n, 1), N(m.HourPickup / n, 1), N(m.HourBuying / n, 1), N(m.HourOther / n, 1),
                        N(m.HourGate / n, 1), m.HourGateMax.ToString(CultureInfo.InvariantCulture), N(m.HourOnHighway / n, 1), N(m.HourBlocked / n, 1),
                        N(m.Arrived / Math.Max(0.5, hours), 1), m.IntakeLearned ? N(m.IntakePerHour, 1) : "-1", N(m.HourWait / n, 1),
                        ch.m_InChosen.ToString(CultureInfo.InvariantCulture), ch.m_PickupChosen.ToString(CultureInfo.InvariantCulture),
                        ch.m_OutChosen.ToString(CultureInfo.InvariantCulture), ch.m_ReceiveChosen.ToString(CultureInfo.InvariantCulture),
                    }));
                }
            }
            foreach (StationModel m in m_Models.Values)
            {
                if (!m.Warehouse) continue;
                m.HourSamples = 0; m.HourGateMax = 0;
                m.HourHeading = m.HourTransferIn = m.HourPickup = m.HourBuying = m.HourOther = 0;
                m.HourGate = m.HourOnHighway = m.HourBlocked = m.HourWait = 0;
            }
            if (lines.Count == 0) return;
            string path = WarehousePath;
            try
            {
                Directory.CreateDirectory(TrafficReportStore.Directory_);
                bool otherHeader = File.Exists(path) && File.ReadLines(path).FirstOrDefault() != WarehouseHeader;
                if (File.Exists(path) && (otherHeader || new FileInfo(path).Length > kMaxWarehouseFileBytes))
                {
                    string old = Path.Combine(Path.GetDirectoryName(path) ?? "",
                        "warehouses-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".old.csv");
                    File.Move(path, old);
                    Logger.Info($"Warehouse report: previous file kept as {Path.GetFileName(old)}.");
                }
                bool writeHeader = !File.Exists(path);
                using (var w = new StreamWriter(path, append: true, Encoding.UTF8))
                {
                    if (writeHeader) w.WriteLine(WarehouseHeader);
                    foreach (string line in lines) w.WriteLine(line);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Warehouse report: could not write {path}: {ex.Message}");
            }
        }

        /// <summary>Stock of the stored goods against the warehouse's limit as the game counts it (prefab limit x building
        /// level x lot size, <c>StorageLimitData.GetAdjustedLimitForWarehouse</c>); -1 when unknown.</summary>
        private float FullPct(Entity warehouse, Entity building, Resource goods)
        {
            if (building == Entity.Null || !EntityManager.Exists(building) || !EntityManager.HasComponent<PrefabRef>(warehouse) ||
                !EntityManager.HasBuffer<Resources>(warehouse)) return -1f;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(warehouse).m_Prefab;
            if (!EntityManager.HasComponent<StorageLimitData>(prefab)) return -1f;
            StorageLimitData limit = EntityManager.GetComponentData<StorageLimitData>(prefab);
            Entity buildingPrefab = EntityManager.HasComponent<PrefabRef>(building) ? EntityManager.GetComponentData<PrefabRef>(building).m_Prefab : Entity.Null;
            SpawnableBuildingData spawnable = buildingPrefab != Entity.Null && EntityManager.HasComponent<SpawnableBuildingData>(buildingPrefab)
                ? EntityManager.GetComponentData<SpawnableBuildingData>(buildingPrefab) : new SpawnableBuildingData { m_Level = 1 };
            BuildingData lot = buildingPrefab != Entity.Null && EntityManager.HasComponent<SpawnableBuildingData>(buildingPrefab) && EntityManager.HasComponent<BuildingData>(buildingPrefab)
                ? EntityManager.GetComponentData<BuildingData>(buildingPrefab) : new BuildingData { m_LotSize = new int2(1, 1) };
            long adjusted = limit.GetAdjustedLimitForWarehouse(spawnable, lot);
            if (adjusted <= 0) return -1f;
            long stock = 0;
            DynamicBuffer<Resources> res = EntityManager.GetBuffer<Resources>(warehouse, true);
            for (int i = 0; i < res.Length; i++) if ((goods & res[i].m_Resource) != Resource.NoResource) stock += res[i].m_Amount;
            return (float)(100.0 * stock / adjusted);
        }

        private static int CountGoods(Resource goods)
        {
            int n = 0;
            for (ulong v = (ulong)goods; v != 0; v &= v - 1) n++;
            return n;
        }

        private static string N(double v, int decimals) => v < 0 ? "-1" : v.ToString("F" + decimals, CultureInfo.InvariantCulture);

        private static string Csv(string s) => s.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
