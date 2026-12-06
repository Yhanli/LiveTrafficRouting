using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using OutsideConnection = Game.Objects.OutsideConnection;
using PathFlags = Game.Pathfind.PathFlags;
using PathInformation = Game.Pathfind.PathInformation;
using PathMethod = Game.Pathfind.PathMethod;
using PathTargetAvailability = Game.Pathfind.PathTargetAvailability;
using ResourceExporter = Game.Companies.ResourceExporter;
using StorageTransfer = Game.Companies.StorageTransfer;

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

        [BurstCompile]
        private struct SampleExportsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PathInformation> m_PathInfoType;
            [ReadOnly] public ComponentLookup<CargoTransportStation> m_StationData;
            public NativeParallelHashMap<Entity, float> m_Seen;
            public NativeParallelHashMap<Entity, Choices> m_Counts;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<PathInformation> paths = chunk.GetNativeArray(ref m_PathInfoType);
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
        private ComponentLookup<CargoTransportStation> m_StationData;
        private ComponentLookup<OutsideConnection> m_OutsideData;
        private NativeParallelHashMap<Entity, float> m_SeenExports;
        private NativeParallelHashMap<Entity, float> m_SeenTransfers;
        private NativeParallelHashMap<Entity, Choices> m_Counts;
        private NativeParallelHashMap<Pair, PairCount> m_Pairs;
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
            m_StationData = GetComponentLookup<CargoTransportStation>(true);
            m_OutsideData = GetComponentLookup<OutsideConnection>(true);
            m_SeenExports = new NativeParallelHashMap<Entity, float>(4096, Allocator.Persistent);
            m_SeenTransfers = new NativeParallelHashMap<Entity, float>(1024, Allocator.Persistent);
            m_Counts = new NativeParallelHashMap<Entity, Choices>(64, Allocator.Persistent);
            m_Pairs = new NativeParallelHashMap<Pair, PairCount>(256, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            m_Job.Complete();
            m_SeenExports.Dispose();
            m_SeenTransfers.Dispose();
            m_Counts.Dispose();
            m_Pairs.Dispose();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            m_Job.Complete();
            m_SeenExports.Clear();
            m_SeenTransfers.Clear();
            m_Counts.Clear();
            m_Pairs.Clear();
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
            m_StationData.Update(this);
            m_OutsideData.Update(this);
            JobHandle handle = new SampleExportsJob
            {
                m_EntityType = m_EntityType,
                m_PathInfoType = m_PathInfoType,
                m_StationData = m_StationData,
                m_Seen = m_SeenExports,
                m_Counts = m_Counts,
            }.Schedule(m_ExporterQuery, Dependency);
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

        internal void Clear()
        {
            m_Job.Complete();
            m_Counts.Clear();
            m_Pairs.Clear();
        }
    }
}
