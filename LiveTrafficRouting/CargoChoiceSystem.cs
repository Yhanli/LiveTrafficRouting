using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using EconomyUtils = Game.Economy.EconomyUtils;
using InstalledUpgrade = Game.Buildings.InstalledUpgrade;
using OutsideConnection = Game.Objects.OutsideConnection;
using PathFlags = Game.Pathfind.PathFlags;
using PathInformation = Game.Pathfind.PathInformation;
using PathMethod = Game.Pathfind.PathMethod;
using PathTargetAvailability = Game.Pathfind.PathTargetAvailability;
using PrefabRef = Game.Prefabs.PrefabRef;
using ResourceExporter = Game.Companies.ResourceExporter;
using Resource = Game.Economy.Resource;
using Resources = Game.Economy.Resources;
using StorageCompany = Game.Companies.StorageCompany;
using StorageLimitData = Game.Companies.StorageLimitData;
using StorageTransfer = Game.Companies.StorageTransfer;
using TradeCost = Game.Companies.TradeCost;
using UpgradeUtils = Game.Prefabs.UpgradeUtils;

namespace LiveTrafficRouting
{
    /// <summary>
    /// Cargo report helper (measurement only): catches the route planner's choices for exports and storage transfers.
    /// The game keeps a finished route search on the exporting company / the storage (<c>PathInformation</c>) only
    /// until <c>ResourceExporterSystem</c> / <c>StorageTransferSystem</c> read it (every 16 frames, at an offset the
    /// update system picks), so a result may live a single frame: this checks every frame and returns at once when no
    /// result is waiting. A 256-frame sampler caught almost none. <see cref="CargoReportSystem"/> collects the counts.
    /// </summary>
    public partial class CargoChoiceSystem : GameSystemBase
    {
        private const int kInterval = 1;

        internal struct Choices
        {
            // Export choices that ended at this station (key Entity.Null: failed or not a cargo station).
            public int m_Exports, m_ExportsFailed;
            // Why failed choices failed (game 1.7.0+): places existed but no route joined them / no start / no end.
            public int m_FailedNoRoute, m_FailedNoStart, m_FailedNoEnd;
            public float m_ExportCost, m_ExportKm;
            // The load of those exports, and the station term each one really paid (the game's formula with its own
            // load, from the station's sell cost and stock when the choice is read, a few frames after the search).
            public double m_ExportLoad;
            public int m_TermN, m_PricedN, m_PricedUnderHalf, m_PricedFarOver;
            public float m_TermSum, m_PricedMeantSum, m_PricedTermSum;
            // Why those under half the meant cost got through: the game had moved the sell cost in the last 32 frames, no
            // export of this good had been seen yet (priced for the default load), or anything else (small load, stock
            // moved, extra cost just started).
            public int m_SlipWiped, m_SlipUnseen, m_SlipOther;
            // Key Entity.Null only: exports that chose somewhere other than a cargo station, by kind of place (an outside
            // connection at the map edge, a warehouse in the city, anything else), and the km to the first two.
            public int m_ElseOutside, m_ElseWarehouse, m_ElseOther;
            public float m_ElseOutsideKm, m_ElseWarehouseKm;
            // Every frame checked, each stored good at this priced station: how often the cost was really there.
            public int m_HoldChecks, m_HoldOk;
            // Storage transfers this station asked for (it is the storage that searched) ...
            public int m_TransfersOut;
            public float m_TransferOutCost, m_TransferOutKm;
            public int m_TransfersOutRoadOnly, m_TransfersOutFailed;
            public int m_PartnerStation, m_PartnerOutside, m_PartnerOther;
            public int m_Sending, m_Receiving;      // goods leave this station / come to it
            // ... and transfers other storages chose this station for.
            public int m_TransfersIn, m_TransfersInRoadOnly;
        }

        private static void CountReason(ref Choices c, PathTargetAvailability reason)
        {
            if (reason == PathTargetAvailability.NoStartTargets) c.m_FailedNoStart++;
            else if (reason == PathTargetAvailability.NoEndTargets) c.m_FailedNoEnd++;
            else if (reason == PathTargetAvailability.HadTargets) c.m_FailedNoRoute++;
        }

        /// <summary>Storage transfer choices involving a warehouse (a storage that is neither a cargo station nor an
        /// outside connection), for warehouses.csv: chosen by another storage (goods into it / picked up from it) and
        /// chosen by the warehouse itself (sending out / receiving).</summary>
        internal struct WarehouseChoices
        {
            public int m_InChosen, m_PickupChosen, m_OutChosen, m_ReceiveChosen;
        }

        internal struct Pair : System.IEquatable<Pair>
        {
            public Entity m_From, m_To;
            public bool Equals(Pair other) => m_From == other.m_From && m_To == other.m_To;
            public override int GetHashCode() => m_From.GetHashCode() * 31 + m_To.GetHashCode();
        }

        internal struct PairCount
        {
            public int m_Count, m_RoadOnly;
            public float m_Km;
        }

        internal struct GoodKey : System.IEquatable<GoodKey>
        {
            public Entity m_Station;
            public ulong m_Good;
            public bool Equals(GoodKey other) => m_Station == other.m_Station && m_Good == other.m_Good;
            public override int GetHashCode() => m_Station.GetHashCode() * 31 + m_Good.GetHashCode();
        }

        private const uint kSlipFrames = 32;

        /// <summary>While exports wait for a route: is the extra cost really in place, per priced station and good? Not
        /// limited to the trucks that chose the station (those that pay go elsewhere, so they can't show it).</summary>
        [BurstCompile]
        private struct HoldCheckJob : IJob
        {
            [ReadOnly] public NativeParallelHashMap<Entity, CargoSharingSystem.Priced> m_Penalties;
            [ReadOnly] public NativeArray<float> m_UsualLoad;
            [ReadOnly] public NativeArray<float> m_SmallLoad;
            [ReadOnly] public BufferLookup<TradeCost> m_TradeCosts;
            [ReadOnly] public BufferLookup<Resources> m_ResourcesData;
            [ReadOnly] public BufferLookup<InstalledUpgrade> m_UpgradeData;
            [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabData;
            [ReadOnly] public ComponentLookup<StorageLimitData> m_LimitData;
            public NativeParallelHashMap<GoodKey, uint> m_WipedAt;
            public NativeParallelHashMap<Entity, Choices> m_Counts;
            public uint m_Frame;

            public void Execute()
            {
                NativeArray<Entity> stations = m_Penalties.GetKeyArray(Allocator.Temp);
                for (int s = 0; s < stations.Length; s++)
                {
                    Entity station = stations[s];
                    CargoSharingSystem.Priced priced = m_Penalties[station];
                    if (priced.m_Penalty <= 0f ||
                        !m_TradeCosts.TryGetBuffer(station, out DynamicBuffer<TradeCost> costs) ||
                        !m_ResourcesData.TryGetBuffer(station, out DynamicBuffer<Resources> stock) ||
                        !m_PrefabData.TryGetComponent(station, out PrefabRef prefab) ||
                        !m_LimitData.TryGetComponent(prefab.m_Prefab, out StorageLimitData limitData)) continue;
                    if (m_UpgradeData.TryGetBuffer(station, out DynamicBuffer<InstalledUpgrade> upgrades))
                    {
                        UpgradeUtils.CombineStats(ref limitData, upgrades, ref m_PrefabData, ref m_LimitData);
                    }
                    if (limitData.m_Limit <= 0) continue;
                    m_Counts.TryGetValue(station, out Choices c);
                    for (int bit = 0; bit < 64; bit++)
                    {
                        Resource r = (Resource)(1UL << bit);
                        if ((priced.m_Stored & r) == Resource.NoResource) continue;
                        float sell = EconomyUtils.GetTradeCost(r, costs).m_SellCost;
                        float free = math.max(0f, (float)((long)limitData.m_Limit - EconomyUtils.GetResources(r, stock)) / limitData.m_Limit);
                        float bonus = CargoSharingSystem.kFullnessWeight * free;
                        float load = CargoSharingSystem.PricedLoad(m_UsualLoad[bit], m_SmallLoad[bit], priced.m_Penalty);
                        float paid = sell * load * 0.01f;
                        c.m_HoldChecks++;
                        if (paid - bonus >= 0.5f * priced.m_Penalty) c.m_HoldOk++;
                        if (paid < 0.9f * (priced.m_Penalty + bonus)) m_WipedAt[new GoodKey { m_Station = station, m_Good = (ulong)r }] = m_Frame;
                    }
                    m_Counts[station] = c;
                }
                stations.Dispose();
            }
        }

        [BurstCompile]
        private struct SampleExportsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PathInformation> m_PathInfoType;
            [ReadOnly] public ComponentTypeHandle<ResourceExporter> m_ExporterType;
            [ReadOnly] public ComponentLookup<CargoTransportStation> m_StationData;
            [ReadOnly] public ComponentLookup<OutsideConnection> m_OutsideData;
            [ReadOnly] public ComponentLookup<StorageCompany> m_StorageData;
            [ReadOnly] public BufferLookup<TradeCost> m_TradeCosts;
            [ReadOnly] public BufferLookup<Resources> m_ResourcesData;
            [ReadOnly] public BufferLookup<InstalledUpgrade> m_UpgradeData;
            [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabData;
            [ReadOnly] public ComponentLookup<StorageLimitData> m_LimitData;
            [ReadOnly] public NativeParallelHashMap<Entity, CargoSharingSystem.Priced> m_Penalties;
            [ReadOnly] public NativeArray<float> m_UsualLoad;
            [ReadOnly] public NativeParallelHashMap<GoodKey, uint> m_WipedAt;
            public uint m_Frame;
            public NativeParallelHashMap<Entity, float> m_Seen;
            public NativeParallelHashMap<Entity, Choices> m_Counts;

            private bool StationTerm(Entity station, ResourceExporter export, out float term)
            {
                term = 0f;
                if (!m_TradeCosts.TryGetBuffer(station, out DynamicBuffer<TradeCost> costs) ||
                    !m_ResourcesData.TryGetBuffer(station, out DynamicBuffer<Resources> stock) ||
                    !m_PrefabData.TryGetComponent(station, out PrefabRef prefab) ||
                    !m_LimitData.TryGetComponent(prefab.m_Prefab, out StorageLimitData limitData)) return false;
                if (m_UpgradeData.TryGetBuffer(station, out DynamicBuffer<InstalledUpgrade> upgrades))
                {
                    UpgradeUtils.CombineStats(ref limitData, upgrades, ref m_PrefabData, ref m_LimitData);
                }
                if (limitData.m_Limit <= 0) return false;
                float sell = 0f;
                for (int k = 0; k < costs.Length; k++)
                {
                    if (costs[k].m_Resource == export.m_Resource) { sell = costs[k].m_SellCost; break; }
                }
                float free = (float)((long)limitData.m_Limit - EconomyUtils.GetResources(export.m_Resource, stock)) / limitData.m_Limit;
                term = math.max(0f, -CargoSharingSystem.kFullnessWeight * free + sell * export.m_Amount * 0.01f);
                return true;
            }

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<PathInformation> paths = chunk.GetNativeArray(ref m_PathInfoType);
                NativeArray<ResourceExporter> exporters = chunk.GetNativeArray(ref m_ExporterType);
                for (int i = 0; i < entities.Length; i++)
                {
                    PathInformation path = paths[i];
                    if ((path.m_State & PathFlags.Pending) != 0) continue;
                    if (m_Seen.TryGetValue(entities[i], out float seen) && seen == path.m_TotalCost) continue;
                    m_Seen[entities[i]] = path.m_TotalCost;
                    bool failed = (path.m_State & PathFlags.Failed) != 0;
                    Entity key = !failed && m_StationData.HasComponent(path.m_Destination) ? path.m_Destination : Entity.Null;
                    m_Counts.TryGetValue(key, out Choices c);
                    if (failed)
                    {
                        c.m_ExportsFailed++;
                        CountReason(ref c, path.m_TargetAvailability);
                    }
                    else
                    {
                        c.m_Exports++;
                        c.m_ExportCost += path.m_TotalCost;
                        c.m_ExportKm += path.m_Distance / 1000f;
                        c.m_ExportLoad += exporters[i].m_Amount;
                        if (key == Entity.Null)
                        {
                            // The game exports to storage companies only: outside connections, cargo stations, warehouses.
                            Entity to = path.m_Destination;
                            float km = path.m_Distance / 1000f;
                            if (m_OutsideData.HasComponent(to)) { c.m_ElseOutside++; c.m_ElseOutsideKm += km; }
                            else if (m_StorageData.HasComponent(to)) { c.m_ElseWarehouse++; c.m_ElseWarehouseKm += km; }
                            else c.m_ElseOther++;
                        }
                        if (key != Entity.Null && StationTerm(key, exporters[i], out float term))
                        {
                            c.m_TermN++;
                            c.m_TermSum += term;
                            if (m_Penalties.TryGetValue(key, out CargoSharingSystem.Priced priced) && priced.m_Penalty > 0f)
                            {
                                float meant = priced.m_Penalty;
                                ulong good = (ulong)exporters[i].m_Resource;
                                c.m_PricedN++;
                                c.m_PricedMeantSum += meant;
                                c.m_PricedTermSum += term;
                                if (term < 0.5f * meant)
                                {
                                    c.m_PricedUnderHalf++;
                                    int bit = math.tzcnt(good);
                                    if (m_WipedAt.TryGetValue(new GoodKey { m_Station = key, m_Good = good }, out uint wiped) &&
                                        m_Frame - wiped <= kSlipFrames) c.m_SlipWiped++;
                                    else if (bit < 64 && m_UsualLoad[bit] <= 0f) c.m_SlipUnseen++;
                                    else c.m_SlipOther++;
                                }
                                if (term > meant + 100f) c.m_PricedFarOver++;
                            }
                        }
                    }
                    m_Counts[key] = c;
                }
            }
        }

        [BurstCompile]
        private struct SampleTransfersJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PathInformation> m_PathInfoType;
            [ReadOnly] public ComponentTypeHandle<StorageTransfer> m_TransferType;
            [ReadOnly] public ComponentLookup<CargoTransportStation> m_StationData;
            [ReadOnly] public ComponentLookup<OutsideConnection> m_OutsideData;
            public NativeParallelHashMap<Entity, float> m_Seen;
            public NativeParallelHashMap<Entity, Choices> m_Counts;
            public NativeParallelHashMap<Pair, PairCount> m_Pairs;
            public NativeParallelHashMap<Entity, WarehouseChoices> m_Warehouses;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<PathInformation> paths = chunk.GetNativeArray(ref m_PathInfoType);
                NativeArray<StorageTransfer> transfers = chunk.GetNativeArray(ref m_TransferType);
                for (int i = 0; i < entities.Length; i++)
                {
                    PathInformation path = paths[i];
                    if ((path.m_State & PathFlags.Pending) != 0) continue;
                    Entity self = entities[i];
                    if (m_Seen.TryGetValue(self, out float seen) && seen == path.m_TotalCost) continue;
                    m_Seen[self] = path.m_TotalCost;

                    bool selfStation = m_StationData.HasComponent(self);
                    bool failed = (path.m_State & PathFlags.Failed) != 0;
                    int amount = transfers[i].m_Amount;
                    // As in StorageTransferSystem: a negative amount pulls goods from the path's origin.
                    Entity partner = amount < 0 ? path.m_Origin : path.m_Destination;
                    bool partnerStation = m_StationData.HasComponent(partner);
                    if (!failed)
                    {
                        if (partner != Entity.Null && !partnerStation && !m_OutsideData.HasComponent(partner))
                        {
                            m_Warehouses.TryGetValue(partner, out WarehouseChoices w);
                            if (amount > 0) w.m_InChosen++; else w.m_PickupChosen++;
                            m_Warehouses[partner] = w;
                        }
                        if (!selfStation && !m_OutsideData.HasComponent(self))
                        {
                            m_Warehouses.TryGetValue(self, out WarehouseChoices w);
                            if (amount > 0) w.m_OutChosen++; else w.m_ReceiveChosen++;
                            m_Warehouses[self] = w;
                        }
                    }
                    if (!selfStation && !partnerStation) continue;
                    // Only roads on the way: the trucks of the storage that sends do the whole trip.
                    bool roadOnly = (path.m_Methods & (PathMethod.Track | PathMethod.CargoTransport | PathMethod.Flying)) == 0;

                    if (selfStation)
                    {
                        m_Counts.TryGetValue(self, out Choices c);
                        if (failed)
                        {
                            c.m_TransfersOutFailed++;
                            CountReason(ref c, path.m_TargetAvailability);
                        }
                        else
                        {
                            c.m_TransfersOut++;
                            c.m_TransferOutCost += path.m_TotalCost;
                            c.m_TransferOutKm += path.m_Distance / 1000f;
                            if (roadOnly) c.m_TransfersOutRoadOnly++;
                            if (partnerStation) c.m_PartnerStation++;
                            else if (m_OutsideData.HasComponent(partner)) c.m_PartnerOutside++;
                            else c.m_PartnerOther++;
                            if (amount > 0) c.m_Sending++; else c.m_Receiving++;
                        }
                        m_Counts[self] = c;
                    }
                    if (failed) continue;
                    if (partnerStation)
                    {
                        m_Counts.TryGetValue(partner, out Choices p);
                        p.m_TransfersIn++;
                        if (roadOnly) p.m_TransfersInRoadOnly++;
                        m_Counts[partner] = p;
                    }
                    // Which way the goods go.
                    var pair = amount > 0 ? new Pair { m_From = self, m_To = partner } : new Pair { m_From = partner, m_To = self };
                    m_Pairs.TryGetValue(pair, out PairCount pc);
                    pc.m_Count++;
                    if (roadOnly) pc.m_RoadOnly++;
                    pc.m_Km += path.m_Distance / 1000f;
                    m_Pairs[pair] = pc;
                }
            }
        }

        private EntityQuery m_ExporterQuery;
        private EntityQuery m_TransferQuery;
        private EntityTypeHandle m_EntityType;
        private ComponentTypeHandle<PathInformation> m_PathInfoType;
        private ComponentTypeHandle<StorageTransfer> m_TransferType;
        private ComponentTypeHandle<ResourceExporter> m_ExporterType;
        private BufferLookup<TradeCost> m_TradeCostData;
        private BufferLookup<Resources> m_ResourcesData;
        private BufferLookup<InstalledUpgrade> m_UpgradeData;
        private ComponentLookup<PrefabRef> m_PrefabData;
        private ComponentLookup<StorageLimitData> m_LimitData;
        private Game.Simulation.SimulationSystem m_SimulationSystem;
        private NativeParallelHashMap<Entity, CargoSharingSystem.Priced> m_Penalties;
        private NativeParallelHashMap<GoodKey, uint> m_WipedAt;
        private NativeArray<float> m_UsualLoad;
        private NativeArray<float> m_SmallLoad;
        private ComponentLookup<CargoTransportStation> m_StationData;
        private ComponentLookup<OutsideConnection> m_OutsideData;
        private ComponentLookup<StorageCompany> m_StorageData;
        private NativeParallelHashMap<Entity, float> m_SeenExports;
        private NativeParallelHashMap<Entity, float> m_SeenTransfers;
        private NativeParallelHashMap<Entity, Choices> m_Counts;
        private NativeParallelHashMap<Pair, PairCount> m_Pairs;
        private NativeParallelHashMap<Entity, WarehouseChoices> m_Warehouses;
        private JobHandle m_Job;

        /// <summary>Set by <see cref="CargoReportSystem"/>: only sample while the cargo report records.</summary>
        internal bool Recording { get; set; }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => kInterval;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_ExporterQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ResourceExporter>(), ComponentType.ReadOnly<PathInformation>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_TransferQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<StorageTransfer>(), ComponentType.ReadOnly<PathInformation>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_EntityType = GetEntityTypeHandle();
            m_PathInfoType = GetComponentTypeHandle<PathInformation>(true);
            m_TransferType = GetComponentTypeHandle<StorageTransfer>(true);
            m_ExporterType = GetComponentTypeHandle<ResourceExporter>(true);
            m_TradeCostData = GetBufferLookup<TradeCost>(true);
            m_ResourcesData = GetBufferLookup<Resources>(true);
            m_UpgradeData = GetBufferLookup<InstalledUpgrade>(true);
            m_PrefabData = GetComponentLookup<PrefabRef>(true);
            m_LimitData = GetComponentLookup<StorageLimitData>(true);
            m_SimulationSystem = World.GetOrCreateSystemManaged<Game.Simulation.SimulationSystem>();
            m_Penalties = new NativeParallelHashMap<Entity, CargoSharingSystem.Priced>(64, Allocator.Persistent);
            m_WipedAt = new NativeParallelHashMap<GoodKey, uint>(1024, Allocator.Persistent);
            m_UsualLoad = new NativeArray<float>(64, Allocator.Persistent);
            m_SmallLoad = new NativeArray<float>(64, Allocator.Persistent);
            m_StationData = GetComponentLookup<CargoTransportStation>(true);
            m_OutsideData = GetComponentLookup<OutsideConnection>(true);
            m_StorageData = GetComponentLookup<StorageCompany>(true);
            m_SeenExports = new NativeParallelHashMap<Entity, float>(4096, Allocator.Persistent);
            m_SeenTransfers = new NativeParallelHashMap<Entity, float>(1024, Allocator.Persistent);
            m_Counts = new NativeParallelHashMap<Entity, Choices>(64, Allocator.Persistent);
            m_Pairs = new NativeParallelHashMap<Pair, PairCount>(256, Allocator.Persistent);
            m_Warehouses = new NativeParallelHashMap<Entity, WarehouseChoices>(256, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            m_Job.Complete();
            m_SeenExports.Dispose();
            m_Penalties.Dispose();
            m_WipedAt.Dispose();
            m_UsualLoad.Dispose();
            m_SmallLoad.Dispose();
            m_SeenTransfers.Dispose();
            m_Counts.Dispose();
            m_Pairs.Dispose();
            m_Warehouses.Dispose();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_Job.Complete();
            m_WipedAt.Clear();
            m_SeenExports.Clear();
            m_SeenTransfers.Clear();
            m_Counts.Clear();
            m_Pairs.Clear();
            m_Warehouses.Clear();
        }

        protected override void OnUpdate()
        {
            if (!Recording) return;
            if (m_ExporterQuery.IsEmptyIgnoreFilter && m_TransferQuery.IsEmptyIgnoreFilter) return;
            m_Job.Complete();
            if (m_SeenExports.Count() > 16384) m_SeenExports.Clear();
            if (m_SeenTransfers.Count() > 8192) m_SeenTransfers.Clear();
            m_EntityType.Update(this);
            m_PathInfoType.Update(this);
            m_TransferType.Update(this);
            m_ExporterType.Update(this);
            m_TradeCostData.Update(this);
            m_ResourcesData.Update(this);
            m_UpgradeData.Update(this);
            m_PrefabData.Update(this);
            m_LimitData.Update(this);
            CargoSharingSystem.CopyPricing(m_Penalties, m_UsualLoad, m_SmallLoad);
            m_StationData.Update(this);
            m_OutsideData.Update(this);
            m_StorageData.Update(this);
            uint frame = m_SimulationSystem.frameIndex;
            JobHandle handle = new HoldCheckJob
            {
                m_Penalties = m_Penalties,
                m_UsualLoad = m_UsualLoad,
                m_SmallLoad = m_SmallLoad,
                m_TradeCosts = m_TradeCostData,
                m_ResourcesData = m_ResourcesData,
                m_UpgradeData = m_UpgradeData,
                m_PrefabData = m_PrefabData,
                m_LimitData = m_LimitData,
                m_WipedAt = m_WipedAt,
                m_Counts = m_Counts,
                m_Frame = frame,
            }.Schedule(Dependency);
            handle = new SampleExportsJob
            {
                m_EntityType = m_EntityType,
                m_PathInfoType = m_PathInfoType,
                m_ExporterType = m_ExporterType,
                m_StationData = m_StationData,
                m_OutsideData = m_OutsideData,
                m_StorageData = m_StorageData,
                m_TradeCosts = m_TradeCostData,
                m_ResourcesData = m_ResourcesData,
                m_UpgradeData = m_UpgradeData,
                m_PrefabData = m_PrefabData,
                m_LimitData = m_LimitData,
                m_Penalties = m_Penalties,
                m_UsualLoad = m_UsualLoad,
                m_WipedAt = m_WipedAt,
                m_Frame = frame,
                m_Seen = m_SeenExports,
                m_Counts = m_Counts,
            }.Schedule(m_ExporterQuery, handle);
            handle = new SampleTransfersJob
            {
                m_EntityType = m_EntityType,
                m_PathInfoType = m_PathInfoType,
                m_TransferType = m_TransferType,
                m_StationData = m_StationData,
                m_OutsideData = m_OutsideData,
                m_Seen = m_SeenTransfers,
                m_Counts = m_Counts,
                m_Pairs = m_Pairs,
                m_Warehouses = m_Warehouses,
            }.Schedule(m_TransferQuery, handle);
            m_Job = handle;
            Dependency = handle;
        }

        /// <summary>Hands over and clears what was counted since the last call. Main thread.</summary>
        internal void Harvest(System.Collections.Generic.Dictionary<Entity, Choices> counts,
            System.Collections.Generic.Dictionary<Pair, PairCount> pairs)
        {
            m_Job.Complete();
            using (NativeKeyValueArrays<Entity, Choices> kv = m_Counts.GetKeyValueArrays(Allocator.Temp))
            {
                for (int i = 0; i < kv.Length; i++)
                {
                    counts.TryGetValue(kv.Keys[i], out Choices a);
                    Choices b = kv.Values[i];
                    a.m_Exports += b.m_Exports; a.m_ExportsFailed += b.m_ExportsFailed;
                    a.m_FailedNoRoute += b.m_FailedNoRoute; a.m_FailedNoStart += b.m_FailedNoStart; a.m_FailedNoEnd += b.m_FailedNoEnd;
                    a.m_ExportCost += b.m_ExportCost; a.m_ExportKm += b.m_ExportKm;
                    a.m_ExportLoad += b.m_ExportLoad; a.m_TermN += b.m_TermN; a.m_TermSum += b.m_TermSum;
                    a.m_PricedN += b.m_PricedN; a.m_PricedMeantSum += b.m_PricedMeantSum; a.m_PricedTermSum += b.m_PricedTermSum;
                    a.m_PricedUnderHalf += b.m_PricedUnderHalf; a.m_PricedFarOver += b.m_PricedFarOver;
                    a.m_SlipWiped += b.m_SlipWiped; a.m_SlipUnseen += b.m_SlipUnseen; a.m_SlipOther += b.m_SlipOther;
                    a.m_ElseOutside += b.m_ElseOutside; a.m_ElseWarehouse += b.m_ElseWarehouse; a.m_ElseOther += b.m_ElseOther;
                    a.m_ElseOutsideKm += b.m_ElseOutsideKm; a.m_ElseWarehouseKm += b.m_ElseWarehouseKm;
                    a.m_HoldChecks += b.m_HoldChecks; a.m_HoldOk += b.m_HoldOk;
                    a.m_TransfersOut += b.m_TransfersOut; a.m_TransferOutCost += b.m_TransferOutCost; a.m_TransferOutKm += b.m_TransferOutKm;
                    a.m_TransfersOutRoadOnly += b.m_TransfersOutRoadOnly; a.m_TransfersOutFailed += b.m_TransfersOutFailed;
                    a.m_PartnerStation += b.m_PartnerStation; a.m_PartnerOutside += b.m_PartnerOutside; a.m_PartnerOther += b.m_PartnerOther;
                    a.m_Sending += b.m_Sending; a.m_Receiving += b.m_Receiving;
                    a.m_TransfersIn += b.m_TransfersIn; a.m_TransfersInRoadOnly += b.m_TransfersInRoadOnly;
                    counts[kv.Keys[i]] = a;
                }
            }
            using (NativeKeyValueArrays<Pair, PairCount> kv = m_Pairs.GetKeyValueArrays(Allocator.Temp))
            {
                for (int i = 0; i < kv.Length; i++)
                {
                    pairs.TryGetValue(kv.Keys[i], out PairCount a);
                    a.m_Count += kv.Values[i].m_Count;
                    a.m_RoadOnly += kv.Values[i].m_RoadOnly;
                    a.m_Km += kv.Values[i].m_Km;
                    pairs[kv.Keys[i]] = a;
                }
            }
            m_Counts.Clear();
            m_Pairs.Clear();
        }

        /// <summary>Hands over and clears the warehouse transfer choices counted since the last call. Main thread.</summary>
        internal void HarvestWarehouses(System.Collections.Generic.Dictionary<Entity, WarehouseChoices> into)
        {
            m_Job.Complete();
            using (NativeKeyValueArrays<Entity, WarehouseChoices> kv = m_Warehouses.GetKeyValueArrays(Allocator.Temp))
            {
                for (int i = 0; i < kv.Length; i++)
                {
                    into.TryGetValue(kv.Keys[i], out WarehouseChoices a);
                    WarehouseChoices b = kv.Values[i];
                    a.m_InChosen += b.m_InChosen; a.m_PickupChosen += b.m_PickupChosen;
                    a.m_OutChosen += b.m_OutChosen; a.m_ReceiveChosen += b.m_ReceiveChosen;
                    into[kv.Keys[i]] = a;
                }
            }
            m_Warehouses.Clear();
        }

        internal void Clear()
        {
            m_Job.Complete();
            m_Counts.Clear();
            m_Pairs.Clear();
            m_Warehouses.Clear();
        }
    }
}
