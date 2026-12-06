using System.Collections.Generic;
using System.Globalization;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Tools;
using Game.UI;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using EconomyUtils = Game.Economy.EconomyUtils;
using InstalledUpgrade = Game.Buildings.InstalledUpgrade;
using PrefabRef = Game.Prefabs.PrefabRef;
using Resource = Game.Economy.Resource;
using Resources = Game.Economy.Resources;
using StorageCompany = Game.Companies.StorageCompany;
using StorageCompanyData = Game.Prefabs.StorageCompanyData;
using StorageLimitData = Game.Companies.StorageLimitData;
using TripNeeded = Game.Citizens.TripNeeded;
using TripPurpose = Game.Citizens.Purpose;
using UpgradeUtils = Game.Prefabs.UpgradeUtils;

namespace LiveTrafficRouting
{
    /// <summary>
    /// Cargo trip limit (option, off by default; only while the mod is on). The game closes a cargo station to exports
    /// while 10+ of its own truck trips wait, and road legs of storage transfers are queued as one truckload per 16 frames
    /// whether or not a truck is free, so a station with slow trucks queues hundreds and stays closed for good
    /// (2,000+ seen). This keeps each cargo station's queue at <see cref="kMaxQueued"/> by removing the newest
    /// storage-transfer trips and putting their goods back in the station's stock (up to its free space for that
    /// resource; the game itself drops such queues with their goods when a station has no trucks or is set inactive).
    /// Safe because the partner storage does not count queued trips (docs/research.md "Can a station's queued
    /// truck-transfer trips be trimmed safely?"). Other trip purposes are left alone.
    /// </summary>
    public partial class CargoTripLimitSystem : GameSystemBase
    {
        /// <summary>Same as the game's converter (CarStorageTransferRequestSystem): at most one trip is added in between.</summary>
        private const int kInterval = 16;
        /// <summary>Trips kept: under the game's 10-trip limit with room for the one the converter may add meanwhile.</summary>
        internal const int kMaxQueued = 7;
        /// <summary>StorageCompanySystem.kStationExportStartAmount.</summary>
        private const long kStationExportStartAmount = 200000;

        internal struct Trimmed
        {
            public int m_Trips;
            public long m_Returned;     // units put back in stock
            public long m_Dropped;      // units that did not fit (the station was full for that resource)
            public int m_DropEvents;    // trips with units dropped
            public long m_DropStockMax; // highest stock of the good when units were dropped
            public long m_Space;        // the station's per-good space at the last drop
        }

        [BurstCompile]
        private struct TrimJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabType;
            [ReadOnly] public BufferTypeHandle<InstalledUpgrade> m_UpgradeType;
            [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabData;
            [ReadOnly] public ComponentLookup<StorageLimitData> m_LimitData;
            [ReadOnly] public ComponentLookup<StorageCompanyData> m_StorageData;
            public BufferTypeHandle<TripNeeded> m_TripType;
            public BufferTypeHandle<Resources> m_ResourcesType;
            public NativeParallelHashMap<Entity, Trimmed> m_Stats;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);
                BufferAccessor<InstalledUpgrade> upgrades = chunk.GetBufferAccessor(ref m_UpgradeType);
                BufferAccessor<TripNeeded> tripAccessor = chunk.GetBufferAccessor(ref m_TripType);
                BufferAccessor<Resources> resourceAccessor = chunk.GetBufferAccessor(ref m_ResourcesType);
                for (int i = 0; i < entities.Length; i++)
                {
                    DynamicBuffer<TripNeeded> trips = tripAccessor[i];
                    if (trips.Length <= kMaxQueued) continue;

                    // Per-resource limit as the game computes it for stations (StorageCompanySystem.ProcessStorage).
                    Entity prefab = prefabs[i].m_Prefab;
                    long perResource = 0;
                    if (m_LimitData.TryGetComponent(prefab, out StorageLimitData limit) && m_StorageData.TryGetComponent(prefab, out StorageCompanyData storage))
                    {
                        if (upgrades.Length != 0)
                        {
                            UpgradeUtils.CombineStats(ref limit, upgrades, i, ref m_PrefabData, ref m_LimitData);
                            UpgradeUtils.CombineStats(ref storage, upgrades, i, ref m_PrefabData, ref m_StorageData);
                        }
                        perResource = limit.m_Limit / math.max(1, EconomyUtils.CountResources(storage.m_StoredResources));
                    }

                    // Goods go back only up to the level where the game starts sending goods out again
                    // (StorageCompanySystem: min(80% of the per-resource limit rounded up to 10,000, 200,000)); the rest
                    // is dropped, as in the game's own clears. Returning up to the full per-good space was tried
                    // (2026-12-06): the stock stayed high, the station kept queuing transfers out and closed again
                    // (Embershade 53% closed vs 29%). Dropping ~8% of what is cancelled keeps the station open.
                    long space = math.min((long)(math.ceil(perResource * 0.8f / 10000f) * 10000f), kStationExportStartAmount);
                    DynamicBuffer<Resources> resources = resourceAccessor[i];
                    m_Stats.TryGetValue(entities[i], out Trimmed s);
                    // Newest first; the oldest ones (first to get a truck) stay.
                    for (int t = trips.Length - 1; t >= 0 && trips.Length > kMaxQueued; t--)
                    {
                        TripNeeded trip = trips[t];
                        if (trip.m_Purpose != TripPurpose.StorageTransfer) continue;
                        int amount = math.max(0, trip.m_Data);
                        long stock = EconomyUtils.GetResources(trip.m_Resource, resources);
                        long free = math.max(0L, space - stock);
                        int back = (int)math.min(amount, free);
                        if (amount > back)
                        {
                            s.m_DropEvents++;
                            s.m_DropStockMax = math.max(s.m_DropStockMax, stock + back);
                            s.m_Space = space;
                        }
                        if (back > 0) EconomyUtils.AddResources(trip.m_Resource, back, resources);
                        trips.RemoveAt(t);
                        s.m_Trips++;
                        s.m_Returned += back;
                        s.m_Dropped += amount - back;
                    }
                    if (s.m_Trips > 0) m_Stats[entities[i]] = s;
                }
            }
        }

        private NameSystem m_NameSystem;
        private EntityQuery m_StationQuery;
        private EntityTypeHandle m_EntityType;
        private ComponentTypeHandle<PrefabRef> m_PrefabType;
        private BufferTypeHandle<InstalledUpgrade> m_UpgradeType;
        private BufferTypeHandle<TripNeeded> m_TripType;
        private BufferTypeHandle<Resources> m_ResourcesType;
        private ComponentLookup<PrefabRef> m_PrefabData;
        private ComponentLookup<StorageLimitData> m_LimitData;
        private ComponentLookup<StorageCompanyData> m_StorageData;
        private NativeParallelHashMap<Entity, Trimmed> m_Stats;
        private JobHandle m_Job;
        private bool m_WasOn;
        // Main thread: totals since the cargo report last collected them, and stations already reported in the log.
        private readonly HashSet<Entity> m_Announced = new HashSet<Entity>();

        public override int GetUpdateInterval(SystemUpdatePhase phase) => kInterval;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_NameSystem = World.GetOrCreateSystemManaged<NameSystem>();
            m_StationQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<CargoTransportStation>(), ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.ReadWrite<TripNeeded>(), ComponentType.ReadWrite<Resources>(),
                },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_EntityType = GetEntityTypeHandle();
            m_PrefabType = GetComponentTypeHandle<PrefabRef>(true);
            m_UpgradeType = GetBufferTypeHandle<InstalledUpgrade>(true);
            m_TripType = GetBufferTypeHandle<TripNeeded>(false);
            m_ResourcesType = GetBufferTypeHandle<Resources>(false);
            m_PrefabData = GetComponentLookup<PrefabRef>(true);
            m_LimitData = GetComponentLookup<StorageLimitData>(true);
            m_StorageData = GetComponentLookup<StorageCompanyData>(true);
            m_Stats = new NativeParallelHashMap<Entity, Trimmed>(16, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            m_Job.Complete();
            m_Stats.Dispose();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_Job.Complete();
            m_Stats.Clear();
            m_Announced.Clear();
        }

        protected override void OnUpdate()
        {
            LiveTrafficSettings settings = Mod.Settings;
            bool on = settings != null && settings.CargoTripLimit && settings.IsActive;
            if (on != m_WasOn)
            {
                Logger.Info(on
                    ? $"Cargo trip limit on: cargo stations keep at most {kMaxQueued} waiting truck trips (extra storage-transfer trips go back to stock up to the level where the station sends goods out again; the rest is dropped)."
                    : "Cargo trip limit off.");
                m_WasOn = on;
                m_Announced.Clear();
            }
            if (!on) return;

            m_Job.Complete();
            m_EntityType.Update(this);
            m_PrefabType.Update(this);
            m_UpgradeType.Update(this);
            m_TripType.Update(this);
            m_ResourcesType.Update(this);
            m_PrefabData.Update(this);
            m_LimitData.Update(this);
            m_StorageData.Update(this);
            m_Job = new TrimJob
            {
                m_EntityType = m_EntityType, m_PrefabType = m_PrefabType, m_UpgradeType = m_UpgradeType,
                m_PrefabData = m_PrefabData, m_LimitData = m_LimitData, m_StorageData = m_StorageData,
                m_TripType = m_TripType, m_ResourcesType = m_ResourcesType, m_Stats = m_Stats,
            }.Schedule(m_StationQuery, Dependency);
            Dependency = m_Job;
        }

        /// <summary>Main thread (cargo report): hands over and clears the counts since the last call, and logs the first
        /// trim of each station (the one that clears an old backlog).</summary>
        internal void Harvest(Dictionary<Entity, Trimmed> into)
        {
            m_Job.Complete();
            if (m_Stats.IsEmpty) return;
            using (NativeKeyValueArrays<Entity, Trimmed> kv = m_Stats.GetKeyValueArrays(Allocator.Temp))
            {
                for (int i = 0; i < kv.Length; i++)
                {
                    Trimmed b = kv.Values[i];
                    into.TryGetValue(kv.Keys[i], out Trimmed a);
                    a.m_Trips += b.m_Trips;
                    a.m_Returned += b.m_Returned;
                    a.m_Dropped += b.m_Dropped;
                    a.m_DropEvents += b.m_DropEvents;
                    a.m_DropStockMax = math.max(a.m_DropStockMax, b.m_DropStockMax);
                    if (b.m_DropEvents > 0) a.m_Space = b.m_Space;
                    into[kv.Keys[i]] = a;
                    if (!EntityManager.Exists(kv.Keys[i])) continue;
                    string name = TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(kv.Keys[i]));
                    if (m_Announced.Add(kv.Keys[i]))
                    {
                        Logger.Info(string.Format(CultureInfo.InvariantCulture,
                            "Cargo trip limit: {0} [{1}:{2}] had a backlog: removed {3} waiting truck-transfer trips, {4} units back in stock, {5} dropped (above the level where the station sends goods out again). Other kinds of waiting trips are kept and driven as usual.",
                            name, kv.Keys[i].Index, kv.Keys[i].Version, b.m_Trips, b.m_Returned, b.m_Dropped));
                    }

                }
            }
            m_Stats.Clear();
        }
    }
}
