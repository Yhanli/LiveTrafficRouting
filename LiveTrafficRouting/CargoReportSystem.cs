using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Simulation;
using Game.Tools;
using Game.UI;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using AirplaneStop = Game.Routes.AirplaneStop;
using BuildingUtils = Game.Buildings.BuildingUtils;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using CurrentDistrict = Game.Areas.CurrentDistrict;
using DeliveryTruck = Game.Vehicles.DeliveryTruck;
using DeliveryTruckFlags = Game.Vehicles.DeliveryTruckFlags;
using Efficiency = Game.Buildings.Efficiency;
using InstalledUpgrade = Game.Buildings.InstalledUpgrade;
using Moving = Game.Objects.Moving;
using OwnedVehicle = Game.Vehicles.OwnedVehicle;
using Owner = Game.Common.Owner;
using PathFlags = Game.Pathfind.PathFlags;
using PathInformation = Game.Pathfind.PathInformation;
using PathOwner = Game.Pathfind.PathOwner;
using PathElement = Game.Pathfind.PathElement;
using CarCurrentLane = Game.Vehicles.CarCurrentLane;
using Curve = Game.Net.Curve;
using Building = Game.Buildings.Building;
using Aggregated = Game.Net.Aggregated;
using PrefabRef = Game.Prefabs.PrefabRef;
using PropertyRenter = Game.Buildings.PropertyRenter;
using Resource = Game.Economy.Resource;
using ResourceExporter = Game.Companies.ResourceExporter;
using Resources = Game.Economy.Resources;
using ShipStop = Game.Routes.ShipStop;
using StorageCompany = Game.Companies.StorageCompany;
using StorageCompanyData = Game.Prefabs.StorageCompanyData;
using StorageLimitData = Game.Companies.StorageLimitData;
using StorageTransferRequest = Game.Companies.StorageTransferRequest;
using TradeCost = Game.Companies.TradeCost;
using TrainStop = Game.Routes.TrainStop;
using Transform = Game.Objects.Transform;
using TransportCompanyData = Game.Companies.TransportCompanyData;
using TransportStation = Game.Buildings.TransportStation;
using TransportStationFlags = Game.Buildings.TransportStationFlags;
using TripNeeded = Game.Citizens.TripNeeded;
using TripPurpose = Game.Citizens.Purpose;
using UpgradeUtils = Game.Prefabs.UpgradeUtils;
using VehicleUtils = Game.Vehicles.VehicleUtils;

namespace LiveTrafficRouting
{
    /// <summary>
    /// Cargo report (measurement only, changes no routing): per cargo station (train, harbour, airport) and game hour.
    /// Incoming trucks (export / buying / transfer; loads; planned vs actual trip; did exporters pick the nearest open
    /// station), the station's own trucks (dispatched, out leg, round trip, stopped), its backlog by purpose, the
    /// export choices the route planner made (cost, distance) and the inputs of the game's export choice (fullness,
    /// learned sell cost, the 10-trip limit). Written to <c>cargo.csv</c> and the log while the "Statistics panel"
    /// setting is on. See docs/research.md section 10 and docs/decisions.md "Cargo stations".
    /// </summary>
    public partial class CargoReportSystem : GameSystemBase
    {
        /// <summary>Samples every 256 frames (about 1.4 game minutes), so truck trip times are measured to about that.</summary>
        private const int kInterval = 256;
        private const double kMinutesPerFrame = 1440.0 / 262144.0;
        /// <summary>A truck this close to its station and (almost) standing still counts as queued at the gate.</summary>
        private const float kGateDistance = 400f;
        private const float kStoppedSpeed = 1f;
        /// <summary>A stopped truck with at most this much route left to its station counts as queued on the access
        /// road (catches queues along long loops and at airports that the 400 m gate measure misses).</summary>
        private const float kAccessRoute = 2000f;
        /// <summary>The game stops offering a cargo station to exporters at this many waiting trips
        /// (<c>ResourcePathfindSetup.kCargoStationMaxTripNeededQueue</c>).</summary>
        private const int kExportQueueLimit = 10;
        /// <summary>Fullness bonus in the game's export choice: <c>-2000 x free share</c>.</summary>
        private const double kFullnessWeight = 2000.0;
        private const long kMaxFileBytes = 20L * 1024 * 1024;

        // Trip kinds.
        private const byte kExport = 0, kBuying = 1, kTransfer = 2, kOwnDelivery = 3, kOwnTransfer = 4, kOwnOther = 5;

        private static string CargoPath => Path.Combine(TrafficReportStore.Directory_, "cargo.csv");

        private struct TruckTrip
        {
            public Entity m_Station;
            public uint m_First;
            public uint m_Last;
            public uint m_OutDone;           // own trucks: frame the truck turned back (0 = still on the way out)
            public float3 m_FirstPos;
            public float3 m_TargetPos;       // own trucks: where the delivery goes
            public float m_PlannedDuration;  // route planner's duration of the planned path (its own units)
            public float m_PlannedKm;
            public int m_Amount;
            public byte m_Kind;
            /// <summary>False when the truck was already on its way when we started watching: its trip time is unknown.</summary>
            public bool m_Fresh;
        }

        /// <summary>Where the cargo stations are and whether exporters can pick them (last sample).</summary>
        private struct StationPoint
        {
            public Entity m_Station;
            public float2 m_Pos;
            public Resource m_Stored;
            public bool m_Open;
        }

        /// <summary>Per station and sample. Key Entity.Null holds city-wide counts (export choices that failed or went
        /// elsewhere).</summary>
        private struct TruckCounts
        {
            public int m_Incoming, m_IncomingBuying, m_IncomingTransfer;
            public long m_ExportLoad, m_BuyingLoad;
            public int m_ExportLoadN, m_BuyingLoadN;
            public int m_QueuedAtGate, m_QueuedAtGateExport, m_QueuedAtGateBuying;
            public int m_QueuedOnAccess, m_QueuedOnAccessExport;
            public int m_Arrivals, m_ExportArrivals;
            public float m_TripMinutes, m_ExportTripMinutes, m_TripKm;
            public float m_PlannedDuration, m_PlannedKm, m_PlannedTripMinutes;
            public int m_PlannedN;
            public int m_Switched;
            public int m_NewExports, m_NewExportsNearest, m_NewExportsToClosed, m_NewExportsCompared;
            public float m_ExtraKm;
            // The station's own trucks.
            public int m_OwnOut, m_OwnReturning, m_OwnStopped, m_OwnOutDelivery, m_OwnOutTransfer;
            public int m_OwnDispatched, m_OwnOutLegs, m_OwnRoundTrips;
            public float m_OwnOutMinutes, m_OwnOutKm, m_OwnRoundMinutes;
        }

        private struct StationSample
        {
            public Entity m_Station;
            public float3 m_Position;
            public Resource m_StoredResources;
            public int m_TripsWaiting;
            public int m_WaitingDelivery, m_WaitingTransfer, m_WaitingExport, m_WaitingOther;
            public int m_TransferRequests;
            public int m_VehiclesOut;
            public int m_MaxVehicles;
            public int m_AvailableVehicles;  // as the game dispatches: max scaled by efficiency (staff, power, ...)
            public float m_Efficiency;       // -1 when the building has no efficiency data
            public long m_Stored;
            public long m_Limit;
            public float m_SellCost;         // average learned sell cost of the stored resources, -1 if none learned yet
            public bool m_StopsActive;
            public bool m_HasRenter;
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
            [ReadOnly] public ComponentTypeHandle<PathInformation> m_PathInfoType;
            [ReadOnly] public ComponentTypeHandle<PathOwner> m_PathOwnerType;
            [ReadOnly] public ComponentTypeHandle<CarCurrentLane> m_CurrentLaneType;
            [ReadOnly] public BufferTypeHandle<PathElement> m_PathElementType;
            [ReadOnly] public ComponentLookup<Curve> m_CurveData;
            [ReadOnly] public ComponentLookup<CargoTransportStation> m_StationData;
            [ReadOnly] public ComponentLookup<Transform> m_TransformData;
            [ReadOnly] public NativeArray<StationPoint> m_Points;
            public NativeParallelHashMap<Entity, TruckTrip> m_Trips;
            public NativeParallelHashMap<Entity, TruckTrip> m_OwnTrips;
            public NativeParallelHashMap<Entity, TruckCounts> m_Counts;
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
                NativeArray<PathInformation> paths = chunk.GetNativeArray(ref m_PathInfoType);
                NativeArray<PathOwner> pathOwners = chunk.GetNativeArray(ref m_PathOwnerType);
                NativeArray<CarCurrentLane> currentLanes = chunk.GetNativeArray(ref m_CurrentLaneType);
                BufferAccessor<PathElement> pathElements = chunk.GetBufferAccessor(ref m_PathElementType);

                for (int i = 0; i < entities.Length; i++)
                {
                    DeliveryTruck truckData = trucks[i];
                    DeliveryTruckFlags flags = truckData.m_State;
                    if ((flags & DeliveryTruckFlags.DummyTraffic) != 0) continue;
                    bool returning = (flags & DeliveryTruckFlags.Returning) != 0;
                    Entity owner = owners.Length != 0 ? owners[i].m_Owner : Entity.Null;
                    Entity target = targets[i].m_Target;
                    Entity truck = entities[i];
                    float3 pos = transforms[i].m_Position;
                    bool stopped = movings.Length != 0 && math.length(movings[i].m_Velocity) < kStoppedSpeed;
                    float plannedDuration = paths.Length != 0 ? paths[i].m_Duration : 0f;
                    float plannedKm = paths.Length != 0 ? paths[i].m_Distance / 1000f : 0f;

                    if (m_StationData.HasComponent(owner)) SampleOwnTruck(truck, owner, target, flags, returning, pos, stopped, plannedDuration, plannedKm);

                    bool toStation = !returning && target != owner && m_StationData.HasComponent(target);
                    bool tracked = m_Trips.TryGetValue(truck, out TruckTrip trip);
                    if (tracked && (!toStation || trip.m_Station != target))
                    {
                        // The trip to that station ended: a new target that is a station means it was sent elsewhere,
                        // anything else (returning, next job) means it got there.
                        if (toStation)
                        {
                            TruckCounts sw = Get(trip.m_Station);
                            sw.m_Switched++;
                            m_Counts[trip.m_Station] = sw;
                        }
                        else AddArrival(ref m_Counts, m_TransformData, trip);
                        m_Trips.Remove(truck);
                        tracked = false;
                    }
                    if (!toStation) continue;

                    byte kind = (flags & DeliveryTruckFlags.Buying) != 0 ? kBuying
                        : (flags & DeliveryTruckFlags.StorageTransfer) != 0 ? kTransfer : kExport;
                    TruckCounts counts = Get(target);
                    if (tracked)
                    {
                        trip.m_Last = m_Frame;
                        m_Trips[truck] = trip;
                    }
                    else
                    {
                        bool fresh = !m_FirstSample;
                        m_Trips[truck] = new TruckTrip
                        {
                            m_Station = target, m_First = m_Frame, m_Last = m_Frame, m_FirstPos = pos, m_Fresh = fresh,
                            m_Kind = kind, m_Amount = truckData.m_Amount, m_PlannedDuration = plannedDuration, m_PlannedKm = plannedKm,
                        };
                        if (fresh && kind == kExport) CompareWithNearest(ref counts, target, truckData.m_Resource, pos);
                    }

                    counts.m_Incoming++;
                    if (kind == kBuying)
                    {
                        counts.m_IncomingBuying++;
                        counts.m_BuyingLoad += truckData.m_Amount;
                        counts.m_BuyingLoadN++;
                    }
                    else if (kind == kTransfer) counts.m_IncomingTransfer++;
                    else
                    {
                        counts.m_ExportLoad += truckData.m_Amount;
                        counts.m_ExportLoadN++;
                    }
                    if (stopped && m_TransformData.TryGetComponent(target, out Transform station) &&
                        math.distance(pos.xz, station.m_Position.xz) < kGateDistance)
                    {
                        counts.m_QueuedAtGate++;
                        if (kind == kExport) counts.m_QueuedAtGateExport++;
                        else if (kind == kBuying) counts.m_QueuedAtGateBuying++;
                    }
                    if (stopped && pathOwners.Length != 0 && pathElements.Length != 0 &&
                        RouteLeft(currentLanes.Length != 0 ? currentLanes[i] : default, pathOwners[i].m_ElementIndex, pathElements[i]) <= kAccessRoute)
                    {
                        counts.m_QueuedOnAccess++;
                        if (kind == kExport) counts.m_QueuedOnAccessExport++;
                    }
                    m_Counts[target] = counts;
                }
            }

            /// <summary>Metres of route left: the rest of the current lane plus the path elements still ahead (stops
            /// counting past the access-road limit).</summary>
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

            /// <summary>An exporter's new trip: was its station the nearest open one that takes the resource?</summary>
            private void CompareWithNearest(ref TruckCounts counts, Entity chosen, Resource resource, float3 pos)
            {
                if (m_Points.Length == 0) return;
                float nearest = float.MaxValue, chosenDist = -1f;
                Entity nearestStation = Entity.Null;
                bool chosenOpen = true;
                for (int k = 0; k < m_Points.Length; k++)
                {
                    StationPoint p = m_Points[k];
                    float d = math.distance(pos.xz, p.m_Pos);
                    if (p.m_Station == chosen)
                    {
                        chosenDist = d;
                        chosenOpen = p.m_Open;
                    }
                    if (!p.m_Open || (p.m_Stored & resource) == Resource.NoResource) continue;
                    if (d < nearest)
                    {
                        nearest = d;
                        nearestStation = p.m_Station;
                    }
                }
                counts.m_NewExports++;
                if (!chosenOpen) counts.m_NewExportsToClosed++;
                if (nearestStation == Entity.Null || chosenDist < 0f) return;
                counts.m_NewExportsCompared++;
                if (nearestStation == chosen) counts.m_NewExportsNearest++;
                counts.m_ExtraKm += math.max(0f, chosenDist - nearest) / 1000f;
            }

            private void SampleOwnTruck(Entity truck, Entity station, Entity target, DeliveryTruckFlags flags, bool returning,
                float3 pos, bool stopped, float plannedDuration, float plannedKm)
            {
                TruckCounts c = Get(station);
                byte kind = (flags & DeliveryTruckFlags.StorageTransfer) != 0 ? kOwnTransfer
                    : (flags & DeliveryTruckFlags.Buying) != 0 ? kOwnOther : kOwnDelivery;
                if (returning) c.m_OwnReturning++;
                else
                {
                    c.m_OwnOut++;
                    if (kind == kOwnTransfer) c.m_OwnOutTransfer++;
                    else if (kind == kOwnDelivery) c.m_OwnOutDelivery++;
                }
                if (stopped) c.m_OwnStopped++;

                if (m_OwnTrips.TryGetValue(truck, out TruckTrip trip) && trip.m_Station == station)
                {
                    trip.m_Last = m_Frame;
                    if (returning && trip.m_OutDone == 0)
                    {
                        trip.m_OutDone = m_Frame;
                        if (trip.m_Fresh)
                        {
                            c.m_OwnOutLegs++;
                            c.m_OwnOutMinutes += (float)((m_Frame - trip.m_First) * kMinutesPerFrame);
                            if (m_TransformData.TryGetComponent(station, out Transform st))
                            {
                                c.m_OwnOutKm += math.distance(st.m_Position.xz, trip.m_TargetPos.xz) / 1000f;
                            }
                        }
                    }
                    m_OwnTrips[truck] = trip;
                }
                else
                {
                    // A truck already heading back when first seen left before we watched: its times are unknown.
                    bool fresh = !m_FirstSample && !returning;
                    float3 targetPos = m_TransformData.TryGetComponent(target, out Transform t) ? t.m_Position : pos;
                    m_OwnTrips[truck] = new TruckTrip
                    {
                        m_Station = station, m_First = m_Frame, m_Last = m_Frame, m_OutDone = returning ? m_Frame : 0u,
                        m_FirstPos = pos, m_TargetPos = targetPos, m_Fresh = fresh, m_Kind = kind,
                        m_PlannedDuration = plannedDuration, m_PlannedKm = plannedKm,
                    };
                    if (fresh) c.m_OwnDispatched++;
                }
                m_Counts[station] = c;
            }

            private TruckCounts Get(Entity station)
            {
                m_Counts.TryGetValue(station, out TruckCounts c);
                return c;
            }
        }

        private static void AddArrival(ref NativeParallelHashMap<Entity, TruckCounts> counts, ComponentLookup<Transform> transforms, TruckTrip trip)
        {
            if (!trip.m_Fresh) return;
            counts.TryGetValue(trip.m_Station, out TruckCounts c);
            // The truck appeared between the previous sample and m_First and arrived between m_Last and the next
            // sample: on average one interval more than we saw.
            float minutes = (float)((trip.m_Last - trip.m_First + kInterval) * kMinutesPerFrame);
            c.m_Arrivals++;
            c.m_TripMinutes += minutes;
            if (trip.m_Kind == kExport)
            {
                c.m_ExportArrivals++;
                c.m_ExportTripMinutes += minutes;
            }
            if (trip.m_PlannedDuration > 0f)
            {
                c.m_PlannedN++;
                c.m_PlannedDuration += trip.m_PlannedDuration;
                c.m_PlannedKm += trip.m_PlannedKm;
                c.m_PlannedTripMinutes += minutes;
            }
            if (transforms.TryGetComponent(trip.m_Station, out Transform station))
            {
                c.m_TripKm += math.distance(trip.m_FirstPos.xz, station.m_Position.xz) / 1000f;
            }
            counts[trip.m_Station] = c;
        }

        /// <summary>Trucks that disappeared: incoming ones drove into their station; a station's own trucks finished
        /// their round trip (or, if they never turned back, their delivery leg).</summary>
        [BurstCompile]
        private struct FinishVanishedJob : IJob
        {
            [ReadOnly] public ComponentLookup<Transform> m_TransformData;
            public NativeParallelHashMap<Entity, TruckTrip> m_Trips;
            public NativeParallelHashMap<Entity, TruckTrip> m_OwnTrips;
            public NativeParallelHashMap<Entity, TruckCounts> m_Counts;
            public uint m_Frame;

            public void Execute()
            {
                NativeArray<Entity> keys = m_Trips.GetKeyArray(Allocator.Temp);
                for (int i = 0; i < keys.Length; i++)
                {
                    TruckTrip trip = m_Trips[keys[i]];
                    if (trip.m_Last == m_Frame) continue;
                    m_Trips.Remove(keys[i]);
                    AddArrival(ref m_Counts, m_TransformData, trip);
                }
                keys.Dispose();

                keys = m_OwnTrips.GetKeyArray(Allocator.Temp);
                for (int i = 0; i < keys.Length; i++)
                {
                    TruckTrip trip = m_OwnTrips[keys[i]];
                    if (trip.m_Last == m_Frame) continue;
                    m_OwnTrips.Remove(keys[i]);
                    if (!trip.m_Fresh) continue;
                    m_Counts.TryGetValue(trip.m_Station, out TruckCounts c);
                    float minutes = (float)((trip.m_Last - trip.m_First + kInterval) * kMinutesPerFrame);
                    if (trip.m_OutDone != 0)
                    {
                        c.m_OwnRoundTrips++;
                        c.m_OwnRoundMinutes += minutes;
                    }
                    else
                    {
                        c.m_OwnOutLegs++;
                        c.m_OwnOutMinutes += minutes;
                        if (m_TransformData.TryGetComponent(trip.m_Station, out Transform st))
                        {
                            c.m_OwnOutKm += math.distance(st.m_Position.xz, trip.m_TargetPos.xz) / 1000f;
                        }
                    }
                    m_Counts[trip.m_Station] = c;
                }
                keys.Dispose();
            }
        }

        [BurstCompile]
        private struct SampleStationsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabType;
            [ReadOnly] public ComponentTypeHandle<Transform> m_TransformType;
            [ReadOnly] public ComponentTypeHandle<TransportStation> m_TransportStationType;
            [ReadOnly] public ComponentTypeHandle<PropertyRenter> m_RenterType;
            [ReadOnly] public BufferTypeHandle<TripNeeded> m_TripNeededType;
            [ReadOnly] public BufferTypeHandle<StorageTransferRequest> m_TransferType;
            [ReadOnly] public BufferTypeHandle<OwnedVehicle> m_OwnedVehicleType;
            [ReadOnly] public BufferTypeHandle<Resources> m_ResourcesType;
            [ReadOnly] public BufferTypeHandle<TradeCost> m_TradeCostType;
            [ReadOnly] public BufferTypeHandle<InstalledUpgrade> m_UpgradeType;
            [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabData;
            [ReadOnly] public ComponentLookup<StorageLimitData> m_LimitData;
            [ReadOnly] public ComponentLookup<StorageCompanyData> m_StorageData;
            [ReadOnly] public ComponentLookup<TransportCompanyData> m_TransportData;
            [ReadOnly] public BufferLookup<Efficiency> m_EfficiencyData;
            [ReadOnly] public BufferLookup<InstalledUpgrade> m_UpgradeData;
            public NativeList<StationSample> m_Samples;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);
                NativeArray<Transform> transforms = chunk.GetNativeArray(ref m_TransformType);
                NativeArray<TransportStation> stations = chunk.GetNativeArray(ref m_TransportStationType);
                BufferAccessor<TripNeeded> tripsNeeded = chunk.GetBufferAccessor(ref m_TripNeededType);
                BufferAccessor<StorageTransferRequest> transfers = chunk.GetBufferAccessor(ref m_TransferType);
                BufferAccessor<OwnedVehicle> vehicles = chunk.GetBufferAccessor(ref m_OwnedVehicleType);
                BufferAccessor<Resources> resources = chunk.GetBufferAccessor(ref m_ResourcesType);
                BufferAccessor<TradeCost> tradeCosts = chunk.GetBufferAccessor(ref m_TradeCostType);
                BufferAccessor<InstalledUpgrade> upgrades = chunk.GetBufferAccessor(ref m_UpgradeType);
                bool hasRenter = chunk.Has(ref m_RenterType);

                for (int i = 0; i < entities.Length; i++)
                {
                    Entity prefab = prefabs[i].m_Prefab;
                    var sample = new StationSample
                    {
                        m_Station = entities[i],
                        m_Position = transforms.Length != 0 ? transforms[i].m_Position : float3.zero,
                        m_TransferRequests = transfers.Length != 0 ? transfers[i].Length : 0,
                        m_VehiclesOut = vehicles.Length != 0 ? vehicles[i].Length : 0,
                        m_StopsActive = stations.Length == 0 || (stations[i].m_Flags & TransportStationFlags.TransportStopsActive) != 0,
                        m_HasRenter = hasRenter,
                        m_SellCost = -1f,
                        m_Efficiency = -1f,
                    };
                    if (tripsNeeded.Length != 0)
                    {
                        DynamicBuffer<TripNeeded> trips = tripsNeeded[i];
                        sample.m_TripsWaiting = trips.Length;
                        for (int k = 0; k < trips.Length; k++)
                        {
                            switch (trips[k].m_Purpose)
                            {
                                case TripPurpose.Delivery: sample.m_WaitingDelivery++; break;
                                case TripPurpose.StorageTransfer: sample.m_WaitingTransfer++; break;
                                case TripPurpose.Exporting: sample.m_WaitingExport++; break;
                                default: sample.m_WaitingOther++; break;
                            }
                        }
                    }
                    if (m_EfficiencyData.HasBuffer(entities[i]))
                    {
                        sample.m_Efficiency = BuildingUtils.GetEfficiency(entities[i], ref m_EfficiencyData);
                    }
                    sample.m_AvailableVehicles = VehicleUtils.GetTransportCompanyAvailableVehicles(entities[i], ref m_EfficiencyData,
                        ref m_PrefabData, ref m_TransportData, ref m_UpgradeData);

                    if (m_TransportData.TryGetComponent(prefab, out TransportCompanyData transport))
                    {
                        if (upgrades.Length != 0) UpgradeUtils.CombineStats(ref transport, upgrades, i, ref m_PrefabData, ref m_TransportData);
                        sample.m_MaxVehicles = transport.m_MaxTransports;
                    }
                    if (m_LimitData.TryGetComponent(prefab, out StorageLimitData limit))
                    {
                        if (upgrades.Length != 0) UpgradeUtils.CombineStats(ref limit, upgrades, i, ref m_PrefabData, ref m_LimitData);
                        sample.m_Limit = limit.m_Limit;
                    }
                    Resource stored = Resource.NoResource;
                    if (m_StorageData.TryGetComponent(prefab, out StorageCompanyData storage))
                    {
                        if (upgrades.Length != 0) UpgradeUtils.CombineStats(ref storage, upgrades, i, ref m_PrefabData, ref m_StorageData);
                        stored = storage.m_StoredResources;
                    }
                    sample.m_StoredResources = stored;
                    if (resources.Length != 0)
                    {
                        DynamicBuffer<Resources> res = resources[i];
                        for (int k = 0; k < res.Length; k++)
                        {
                            if ((res[k].m_Resource & stored) != Resource.NoResource) sample.m_Stored += res[k].m_Amount;
                        }
                    }
                    if (tradeCosts.Length != 0)
                    {
                        DynamicBuffer<TradeCost> costs = tradeCosts[i];
                        float sum = 0f;
                        int n = 0;
                        for (int k = 0; k < costs.Length; k++)
                        {
                            if ((costs[k].m_Resource & stored) == Resource.NoResource || costs[k].m_SellCost <= 0f) continue;
                            sum += costs[k].m_SellCost;
                            n++;
                        }
                        if (n > 0) sample.m_SellCost = sum / n;
                    }
                    m_Samples.Add(sample);
                }
            }
        }

        /// <summary>One station's sums over the game hour (truck counts are summed over samples).</summary>
        private sealed class StationHour
        {
            public int Samples;
            public TruckCounts Sum;          // m_* counts summed over the hour's samples
            public int QueuedAtGateMax, QueuedOnAccessMax;
            public double Available, EfficiencySum;
            public int EfficiencySamples;
            public double Waiting, WaitingDelivery, WaitingTransfer, WaitingExport, WaitingOther;
            public int WaitingMax, WaitingFirst = -1, WaitingLast, ClosedSamples, StopsActiveSamples;
            public double Transfers;
            public double BusySum, OwnedSum;
            public int BusySamples, AllOutSamples;
            public double FillSum;
            public int FillSamples;
            public double SellSum;
            public int SellSamples;
            public bool HasRenter;
            public double SharePenaltySum;  // gradual sharing's extra cost, summed over samples
            public double WaitSum;          // sharing's expected wait for a truck sent now, summed over samples
            public int WaitSamples;
            public float Intake = -1, MinutesPerKm = -1;   // sharing's learned values (last sample)
            // Sharing (2026-12-05): what the queue costs others, summed over samples, and the last lever check.
            public double OnHighwaySum, BlockedSum, LongStoppedSum, SteerWaitingSum;
            public int SpillSamples, PressureSamples, SpillOldRuleSamples;
            public float TermAvg = -1, TermMin = -1, TermSmall = -1;
            public int GoodsCovered = -1, GoodsReached = -1;
        }

        private SimulationSystem m_SimulationSystem;
        private TimeSystem m_TimeSystem;
        private NameSystem m_NameSystem;
        private EntityQuery m_TruckQuery;
        private EntityQuery m_StationQuery;
        private EntityQuery m_StopQuery;

        private EntityTypeHandle m_EntityType;
        private ComponentTypeHandle<DeliveryTruck> m_TruckType;
        private ComponentTypeHandle<Target> m_TargetType;
        private ComponentTypeHandle<Owner> m_OwnerType;
        private ComponentTypeHandle<Transform> m_TransformType;
        private ComponentTypeHandle<Moving> m_MovingType;
        private ComponentTypeHandle<PathInformation> m_PathInfoType;
        private ComponentTypeHandle<PathOwner> m_PathOwnerType;
        private ComponentTypeHandle<CarCurrentLane> m_CurrentLaneType;
        private BufferTypeHandle<PathElement> m_PathElementType;
        private ComponentLookup<Curve> m_CurveData;
        private ComponentLookup<CargoTransportStation> m_StationData;
        private ComponentLookup<Transform> m_TransformData;
        private ComponentTypeHandle<PrefabRef> m_PrefabType;
        private ComponentTypeHandle<TransportStation> m_TransportStationType;
        private ComponentTypeHandle<PropertyRenter> m_RenterType;
        private BufferTypeHandle<TripNeeded> m_TripNeededType;
        private BufferTypeHandle<StorageTransferRequest> m_TransferType;
        private BufferTypeHandle<OwnedVehicle> m_OwnedVehicleType;
        private BufferTypeHandle<Resources> m_ResourcesType;
        private BufferTypeHandle<TradeCost> m_TradeCostType;
        private BufferTypeHandle<InstalledUpgrade> m_UpgradeType;
        private ComponentLookup<PrefabRef> m_PrefabData;
        private ComponentLookup<StorageLimitData> m_LimitData;
        private ComponentLookup<StorageCompanyData> m_StorageData;
        private ComponentLookup<TransportCompanyData> m_TransportData;
        private BufferLookup<Efficiency> m_EfficiencyData;
        private BufferLookup<InstalledUpgrade> m_UpgradeData;

        private NativeParallelHashMap<Entity, TruckTrip> m_Trips;
        private NativeParallelHashMap<Entity, TruckTrip> m_OwnTrips;
        private NativeParallelHashMap<Entity, TruckCounts> m_Counts;
        private NativeList<StationSample> m_Samples;
        private NativeList<StationPoint> m_Points;
        private JobHandle m_LastJob;
        private bool m_Pending;
        private bool m_Watching;        // false until the first sample: trucks seen then were already on their way
        private bool m_RenterChecked;

        private DateTime m_HourKey = DateTime.MinValue;
        private bool m_HourPartial = true;
        private int m_HourSamples;
        private string m_HourRunId = "";
        private string m_HourMode = "";
        private Dictionary<Entity, StationHour> m_Hour = new Dictionary<Entity, StationHour>();
        private CargoChoiceSystem m_ChoiceSystem;
        private CargoTripLimitSystem m_TripLimitSystem;
        private Dictionary<Entity, CargoTripLimitSystem.Trimmed> m_HourTrimmed = new Dictionary<Entity, CargoTripLimitSystem.Trimmed>();
        // Route planner choices (export and storage transfer) caught by CargoChoiceSystem, summed over the hour.
        private Dictionary<Entity, CargoChoiceSystem.Choices> m_HourChoices = new Dictionary<Entity, CargoChoiceSystem.Choices>();
        private Dictionary<CargoChoiceSystem.Pair, CargoChoiceSystem.PairCount> m_HourPairs = new Dictionary<CargoChoiceSystem.Pair, CargoChoiceSystem.PairCount>();
        private readonly Dictionary<Entity, string> m_Kinds = new Dictionary<Entity, string>();

        public override int GetUpdateInterval(SystemUpdatePhase phase) => kInterval;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_TimeSystem = World.GetOrCreateSystemManaged<TimeSystem>();
            m_NameSystem = World.GetOrCreateSystemManaged<NameSystem>();
            m_ChoiceSystem = World.GetOrCreateSystemManaged<CargoChoiceSystem>();
            m_TripLimitSystem = World.GetOrCreateSystemManaged<CargoTripLimitSystem>();

            m_TruckQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<DeliveryTruck>(), ComponentType.ReadOnly<Target>(), ComponentType.ReadOnly<Transform>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Objects.Unspawned>() },
            });
            m_StationQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CargoTransportStation>(), ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_StopQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Owner>() },
                Any = new[] { ComponentType.ReadOnly<TrainStop>(), ComponentType.ReadOnly<ShipStop>(), ComponentType.ReadOnly<AirplaneStop>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });

            m_EntityType = GetEntityTypeHandle();
            m_TruckType = GetComponentTypeHandle<DeliveryTruck>(true);
            m_TargetType = GetComponentTypeHandle<Target>(true);
            m_OwnerType = GetComponentTypeHandle<Owner>(true);
            m_TransformType = GetComponentTypeHandle<Transform>(true);
            m_MovingType = GetComponentTypeHandle<Moving>(true);
            m_PathInfoType = GetComponentTypeHandle<PathInformation>(true);
            m_PathOwnerType = GetComponentTypeHandle<PathOwner>(true);
            m_CurrentLaneType = GetComponentTypeHandle<CarCurrentLane>(true);
            m_PathElementType = GetBufferTypeHandle<PathElement>(true);
            m_CurveData = GetComponentLookup<Curve>(true);
            m_StationData = GetComponentLookup<CargoTransportStation>(true);
            m_TransformData = GetComponentLookup<Transform>(true);
            m_PrefabType = GetComponentTypeHandle<PrefabRef>(true);
            m_TransportStationType = GetComponentTypeHandle<TransportStation>(true);
            m_RenterType = GetComponentTypeHandle<PropertyRenter>(true);
            m_TripNeededType = GetBufferTypeHandle<TripNeeded>(true);
            m_TransferType = GetBufferTypeHandle<StorageTransferRequest>(true);
            m_OwnedVehicleType = GetBufferTypeHandle<OwnedVehicle>(true);
            m_ResourcesType = GetBufferTypeHandle<Resources>(true);
            m_TradeCostType = GetBufferTypeHandle<TradeCost>(true);
            m_UpgradeType = GetBufferTypeHandle<InstalledUpgrade>(true);
            m_PrefabData = GetComponentLookup<PrefabRef>(true);
            m_LimitData = GetComponentLookup<StorageLimitData>(true);
            m_StorageData = GetComponentLookup<StorageCompanyData>(true);
            m_TransportData = GetComponentLookup<TransportCompanyData>(true);
            m_EfficiencyData = GetBufferLookup<Efficiency>(true);
            m_UpgradeData = GetBufferLookup<InstalledUpgrade>(true);

            m_Trips = new NativeParallelHashMap<Entity, TruckTrip>(4096, Allocator.Persistent);
            m_OwnTrips = new NativeParallelHashMap<Entity, TruckTrip>(512, Allocator.Persistent);
            m_Counts = new NativeParallelHashMap<Entity, TruckCounts>(64, Allocator.Persistent);
            m_Samples = new NativeList<StationSample>(64, Allocator.Persistent);
            m_Points = new NativeList<StationPoint>(64, Allocator.Persistent);
            Logger.Info("CargoReportSystem created.");
        }

        protected override void OnDestroy()
        {
            m_LastJob.Complete();
            m_Trips.Dispose();
            m_OwnTrips.Dispose();
            m_Counts.Dispose();
            m_Samples.Dispose();
            m_Points.Dispose();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Reset();
            m_RenterChecked = false;
            m_Kinds.Clear();
        }

        private void Reset()
        {
            m_LastJob.Complete();
            m_Pending = false;
            m_Watching = false;
            m_Trips.Clear();
            m_OwnTrips.Clear();
            m_Counts.Clear();
            m_Samples.Clear();
            m_Points.Clear();
            m_HourKey = DateTime.MinValue;
            m_HourPartial = true;
            m_HourSamples = 0;
            m_Hour = new Dictionary<Entity, StationHour>();
            m_HourChoices = new Dictionary<Entity, CargoChoiceSystem.Choices>();
            m_HourPairs = new Dictionary<CargoChoiceSystem.Pair, CargoChoiceSystem.PairCount>();
            m_ChoiceSystem?.Clear();
        }

        protected override void OnUpdate()
        {
            LiveTrafficSettings settings = Mod.Settings;
            if (settings != null && !settings.ShowStatistics)
            {
                m_ChoiceSystem.Recording = false;
                if (m_Watching || m_Pending) Reset();
                return;
            }
            m_ChoiceSystem.Recording = true;

            // 1. Fold in the sample scheduled last time.
            m_LastJob.Complete();
            if (m_Pending)
            {
                AddSample();
                m_Pending = false;
            }

            // 2. New game hour: write the previous one (not the first, which began before we watched).
            DateTime now = m_TimeSystem.GetCurrentDateTime();
            DateTime hourKey = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
            if (hourKey != m_HourKey)
            {
                if (m_HourKey != DateTime.MinValue && !m_HourPartial && m_HourSamples > 0) FinishHour();
                m_HourPartial = m_HourKey == DateTime.MinValue;
                m_HourKey = hourKey;
                m_HourSamples = 0;
                m_Hour = new Dictionary<Entity, StationHour>();
                m_HourChoices = new Dictionary<Entity, CargoChoiceSystem.Choices>();
                m_HourPairs = new Dictionary<CargoChoiceSystem.Pair, CargoChoiceSystem.PairCount>();
                m_HourTrimmed = new Dictionary<Entity, CargoTripLimitSystem.Trimmed>();
            }
            // A run (mode or settings) that changes within the hour makes it a mixed hour: don't record it.
            string runId = TrafficReportStore.CurrentRunId ?? "";
            string mode = settings == null || settings.IsActive ? "Live" : "Native";
            if (m_HourSamples > 0 && (runId != m_HourRunId || mode != m_HourMode)) m_HourPartial = true;
            m_HourRunId = runId;
            m_HourMode = mode;

            // 3. Schedule the next sample.
            uint frame = m_SimulationSystem.frameIndex;
            m_Counts.Clear();
            m_Samples.Clear();
            m_EntityType.Update(this);
            m_TruckType.Update(this);
            m_TargetType.Update(this);
            m_OwnerType.Update(this);
            m_TransformType.Update(this);
            m_MovingType.Update(this);
            m_PathInfoType.Update(this);
            m_PathOwnerType.Update(this);
            m_CurrentLaneType.Update(this);
            m_PathElementType.Update(this);
            m_CurveData.Update(this);
            m_StationData.Update(this);
            m_TransformData.Update(this);
            m_PrefabType.Update(this);
            m_TransportStationType.Update(this);
            m_RenterType.Update(this);
            m_TripNeededType.Update(this);
            m_TransferType.Update(this);
            m_OwnedVehicleType.Update(this);
            m_ResourcesType.Update(this);
            m_TradeCostType.Update(this);
            m_UpgradeType.Update(this);
            m_PrefabData.Update(this);
            m_LimitData.Update(this);
            m_StorageData.Update(this);
            m_TransportData.Update(this);
            m_EfficiencyData.Update(this);
            m_UpgradeData.Update(this);

            JobHandle handle = new SampleTrucksJob
            {
                m_EntityType = m_EntityType,
                m_TruckType = m_TruckType,
                m_TargetType = m_TargetType,
                m_OwnerType = m_OwnerType,
                m_TransformType = m_TransformType,
                m_MovingType = m_MovingType,
                m_PathInfoType = m_PathInfoType,
                m_PathOwnerType = m_PathOwnerType,
                m_CurrentLaneType = m_CurrentLaneType,
                m_PathElementType = m_PathElementType,
                m_CurveData = m_CurveData,
                m_StationData = m_StationData,
                m_TransformData = m_TransformData,
                m_Points = m_Points.AsArray(),
                m_Trips = m_Trips,
                m_OwnTrips = m_OwnTrips,
                m_Counts = m_Counts,
                m_Frame = frame,
                m_FirstSample = !m_Watching,
            }.Schedule(m_TruckQuery, Dependency);
            handle = new FinishVanishedJob
            {
                m_TransformData = m_TransformData,
                m_Trips = m_Trips,
                m_OwnTrips = m_OwnTrips,
                m_Counts = m_Counts,
                m_Frame = frame,
            }.Schedule(handle);
            handle = new SampleStationsJob
            {
                m_EntityType = m_EntityType,
                m_PrefabType = m_PrefabType,
                m_TransformType = m_TransformType,
                m_TransportStationType = m_TransportStationType,
                m_RenterType = m_RenterType,
                m_TripNeededType = m_TripNeededType,
                m_TransferType = m_TransferType,
                m_OwnedVehicleType = m_OwnedVehicleType,
                m_ResourcesType = m_ResourcesType,
                m_TradeCostType = m_TradeCostType,
                m_UpgradeType = m_UpgradeType,
                m_PrefabData = m_PrefabData,
                m_LimitData = m_LimitData,
                m_StorageData = m_StorageData,
                m_TransportData = m_TransportData,
                m_EfficiencyData = m_EfficiencyData,
                m_UpgradeData = m_UpgradeData,
                m_Samples = m_Samples,
            }.Schedule(m_StationQuery, handle);

            m_LastJob = handle;
            Dependency = handle;
            m_Pending = true;
            m_Watching = true;
        }

        private StationHour Hour(Entity station)
        {
            if (!m_Hour.TryGetValue(station, out StationHour h)) m_Hour[station] = h = new StationHour();
            return h;
        }

        private void AddSample()
        {
            m_HourSamples++;
            m_ChoiceSystem.Harvest(m_HourChoices, m_HourPairs);
            m_TripLimitSystem.Harvest(m_HourTrimmed);
            if (!m_RenterChecked && m_Samples.Length > 0)
            {
                m_RenterChecked = true;
                int renters = 0;
                for (int i = 0; i < m_Samples.Length; i++) if (m_Samples[i].m_HasRenter) renters++;
                // The export choice only counts how full a storage is for buildings that rent a property
                // (ResourcePathfindSetup.SetupResourceExportJob); cargo stations rent themselves.
                Logger.Info($"Cargo report: {m_Samples.Length} cargo stations, {renters} with a property renter " +
                            $"(export choice counts how full they are), {m_Samples.Length - renters} without (fullness ignored).");
                UpdateKinds();
                for (int i = 0; i < m_Samples.Length; i++)
                {
                    StationSample s = m_Samples[i];
                    Entity e = s.m_Station;
                    Logger.Info(string.Format(CultureInfo.InvariantCulture,
                        "  Cargo station [{0}] {1} ({2}) at x {3}, z {4}{5}: trucks {6} usable of {7}, efficiency {8}, " +
                        "waiting trips {9} (delivery {10}, transfer {11}, export {12}, other {13}), full {14}",
                        Id(e), Name(e), Kind(e), Signed(s.m_Position.x), Signed(s.m_Position.z), DistrictSuffix(e),
                        s.m_AvailableVehicles, s.m_MaxVehicles, s.m_Efficiency >= 0f ? F(100.0 * s.m_Efficiency, 0) + "%" : "n/a",
                        s.m_TripsWaiting, s.m_WaitingDelivery, s.m_WaitingTransfer, s.m_WaitingExport, s.m_WaitingOther,
                        s.m_Limit > 0 ? F(100.0 * s.m_Stored / s.m_Limit, 0) + "%" : "n/a"));
                }
            }

            m_Points.Clear();
            for (int i = 0; i < m_Samples.Length; i++)
            {
                StationSample s = m_Samples[i];
                m_Points.Add(new StationPoint
                {
                    m_Station = s.m_Station, m_Pos = s.m_Position.xz, m_Stored = s.m_StoredResources,
                    m_Open = s.m_TripsWaiting < kExportQueueLimit && s.m_StopsActive,
                });

                StationHour h = Hour(s.m_Station);
                h.Samples++;
                h.HasRenter = s.m_HasRenter;
                h.Waiting += s.m_TripsWaiting;
                h.WaitingDelivery += s.m_WaitingDelivery;
                h.WaitingTransfer += s.m_WaitingTransfer;
                h.WaitingExport += s.m_WaitingExport;
                h.WaitingOther += s.m_WaitingOther;
                h.WaitingMax = Math.Max(h.WaitingMax, s.m_TripsWaiting);
                if (h.WaitingFirst < 0) h.WaitingFirst = s.m_TripsWaiting;
                h.WaitingLast = s.m_TripsWaiting;
                if (s.m_TripsWaiting >= kExportQueueLimit) h.ClosedSamples++;
                h.SharePenaltySum += CargoSharingSystem.SharePenalty(s.m_Station);
                if (CargoSharingSystem.TryGetForecast(s.m_Station, out float wait, out float intake, out float perKm))
                {
                    h.WaitSum += wait;
                    h.WaitSamples++;
                    h.Intake = intake;
                    h.MinutesPerKm = perKm;
                }
                if (CargoSharingSystem.TryGetPressure(s.m_Station, out int onHighway, out int blocked, out int longStopped, out bool spill,
                        out float termAvg, out float termMin, out float termSmall, out int covered, out int reached,
                        out int steerWaiting, out bool spillOldRule))
                {
                    h.SteerWaitingSum += steerWaiting;
                    if (spillOldRule) h.SpillOldRuleSamples++;
                    h.OnHighwaySum += onHighway;
                    h.BlockedSum += blocked;
                    h.LongStoppedSum += longStopped;
                    if (spill) h.SpillSamples++;
                    h.PressureSamples++;
                    h.TermAvg = termAvg; h.TermMin = termMin; h.TermSmall = termSmall; h.GoodsCovered = covered; h.GoodsReached = reached;
                }
                if (s.m_StopsActive) h.StopsActiveSamples++;
                h.Transfers += s.m_TransferRequests;
                h.Available += s.m_AvailableVehicles;
                h.OwnedSum += s.m_VehiclesOut;
                if (s.m_Efficiency >= 0f)
                {
                    h.EfficiencySum += s.m_Efficiency;
                    h.EfficiencySamples++;
                }
                if (s.m_MaxVehicles > 0)
                {
                    h.BusySum += Math.Min(1.0, (double)s.m_VehiclesOut / s.m_MaxVehicles);
                    h.BusySamples++;
                    if (s.m_VehiclesOut >= s.m_MaxVehicles) h.AllOutSamples++;
                }
                if (s.m_Limit > 0)
                {
                    h.FillSum += Math.Min(1.0, (double)s.m_Stored / s.m_Limit);
                    h.FillSamples++;
                }
                if (s.m_SellCost >= 0f)
                {
                    h.SellSum += s.m_SellCost;
                    h.SellSamples++;
                }
            }

            using (NativeKeyValueArrays<Entity, TruckCounts> kv = m_Counts.GetKeyValueArrays(Allocator.Temp))
            {
                for (int i = 0; i < kv.Length; i++)
                {
                    TruckCounts c = kv.Values[i];
                    StationHour h = Hour(kv.Keys[i]);
                    Add(ref h.Sum, c);
                    h.QueuedAtGateMax = Math.Max(h.QueuedAtGateMax, c.m_QueuedAtGate);
                    h.QueuedOnAccessMax = Math.Max(h.QueuedOnAccessMax, c.m_QueuedOnAccess);
                }
            }
        }

        private CargoChoiceSystem.Choices Choice(Entity e) => m_HourChoices.TryGetValue(e, out CargoChoiceSystem.Choices c) ? c : default;

        private static void Add(ref TruckCounts a, TruckCounts b)
        {
            a.m_Incoming += b.m_Incoming; a.m_IncomingBuying += b.m_IncomingBuying; a.m_IncomingTransfer += b.m_IncomingTransfer;
            a.m_ExportLoad += b.m_ExportLoad; a.m_BuyingLoad += b.m_BuyingLoad;
            a.m_ExportLoadN += b.m_ExportLoadN; a.m_BuyingLoadN += b.m_BuyingLoadN;
            a.m_QueuedAtGate += b.m_QueuedAtGate; a.m_QueuedAtGateExport += b.m_QueuedAtGateExport; a.m_QueuedAtGateBuying += b.m_QueuedAtGateBuying;
            a.m_QueuedOnAccess += b.m_QueuedOnAccess; a.m_QueuedOnAccessExport += b.m_QueuedOnAccessExport;
            a.m_Arrivals += b.m_Arrivals; a.m_ExportArrivals += b.m_ExportArrivals;
            a.m_TripMinutes += b.m_TripMinutes; a.m_ExportTripMinutes += b.m_ExportTripMinutes; a.m_TripKm += b.m_TripKm;
            a.m_PlannedDuration += b.m_PlannedDuration; a.m_PlannedKm += b.m_PlannedKm; a.m_PlannedTripMinutes += b.m_PlannedTripMinutes;
            a.m_PlannedN += b.m_PlannedN;
            a.m_Switched += b.m_Switched;
            a.m_NewExports += b.m_NewExports; a.m_NewExportsNearest += b.m_NewExportsNearest;
            a.m_NewExportsToClosed += b.m_NewExportsToClosed; a.m_NewExportsCompared += b.m_NewExportsCompared;
            a.m_ExtraKm += b.m_ExtraKm;
            a.m_OwnOut += b.m_OwnOut; a.m_OwnReturning += b.m_OwnReturning; a.m_OwnStopped += b.m_OwnStopped;
            a.m_OwnOutDelivery += b.m_OwnOutDelivery; a.m_OwnOutTransfer += b.m_OwnOutTransfer;
            a.m_OwnDispatched += b.m_OwnDispatched; a.m_OwnOutLegs += b.m_OwnOutLegs; a.m_OwnRoundTrips += b.m_OwnRoundTrips;
            a.m_OwnOutMinutes += b.m_OwnOutMinutes; a.m_OwnOutKm += b.m_OwnOutKm; a.m_OwnRoundMinutes += b.m_OwnRoundMinutes;
        }

        internal const string Header =
            "RealTime,GameTime,City,RunId,Mode,StationId,Station,Kind,District,Street,X,Z,Samples," +
            // incoming trucks
            "TrucksHeadingAvg,TruckSharePct,HeadingExportAvg,HeadingBuyingAvg,HeadingTransferAvg,ExportLoadAvg,BuyingLoadAvg," +
            "QueuedAtGateAvg,QueuedAtGateMax,QueuedAtGateExportAvg,QueuedAtGateBuyingAvg," +
            "ArrivalsPerHour,AvgTripMin,AvgTripKmStraight,ExportArrivals,ExportTripMin,PlannedKmAvg,PlannedDurationAvg,ActualMinPerPlannedUnit," +
            "SentElsewhere,NewExports,PickedNearestOpenPct,ExtraKmVsNearestOpen,NewExportsToClosed," +
            // the route planner's export choices
            "ExportChoices,ChoiceCostAvg,ChoiceKmAvg,EstFullnessTerm,EstSellTerm," +
            // storage transfers: chosen by this station (out) or by another storage with this station as partner (in)
            "TransferChoicesOut,TransferOutCostAvg,TransferOutKmAvg,TransferOutRoadOnlyPct,TransferOutFailed," +
            "TransferPartnerStation,TransferPartnerOutside,TransferPartnerOther,TransferSending,TransferReceiving," +
            "TransferChoicesIn,TransferInRoadOnlyPct," +
            // the station's own trucks
            "MaxVehicles,AvailableVehiclesAvg,EfficiencyPct,OwnedVehiclesAvg,VehiclesBusyPct,AllVehiclesOutPct," +
            "OwnOutAvg,OwnOutDeliveryAvg,OwnOutTransferAvg,OwnReturningAvg,OwnNotOnRoadAvg,OwnStoppedAvg," +
            "OwnDispatched,OwnOutLegMin,OwnOutKmStraight,OwnRoundTrips,OwnRoundTripMin," +
            // backlog and storage
            "TripsWaitingAvg,TripsWaitingMax,TripsWaitingStart,TripsWaitingEnd,WaitingDeliveryAvg,WaitingTransferAvg,WaitingExportAvg,WaitingOtherAvg," +
            "ClosedToExportsPct,TransferRequestsAvg,FullPct,SellCostAvg,StopsActivePct,HasPropertyRenter," +
            "TripLimitRemovedTrips,TripLimitReturnedUnits,TripLimitDroppedUnits,SharingExtraCostAvg," +
            "SharingExpectedWaitMin,SharingIntakePerHour,SharingMinPerKm," +
            // sharing: what the queue costs others, and the station term the export search really sees (last check)
            "SharingWaitingOnHighwayAvg,SharingOthersBlockedAvg,SharingLongStoppedAvg,SharingSpillPct," +
            "SharingTermAvg,SharingTermMin,SharingGoodsCovered,SharingGoodsReached," +
            // stopped trucks heading here with <= 2 km of route left (queue along the access road, wherever it is)
            "QueuedOnAccessAvg,QueuedOnAccessMax,QueuedOnAccessExportAvg," +
            // station queue price: lot lanes, share of samples priced, pressure 0-1, most extra route cost (all lot lanes)
            "TripLimitDropTrips,TripLimitDropStockMax,TripLimitSpace," +
            // sharing: the term for a small load (hourly check), and what the exports that chose this station really paid:
            // their load, their term, and for those that chose it while it had an extra cost: how many, the cost meant,
            // the cost paid, share that paid under half of it, share that paid over 100 more
            "SharingTermSmallLoad,ChoiceLoadAvg,ChoiceTermAvg,PricedChoices,PricedMeantAvg,PricedPaidAvg,PricedUnderHalfPct,PricedFarOverPct," +
            // sharing: how often the extra cost was really in place (all stored goods, every frame with exports waiting),
            // and why the exports that paid under half got through: cost moved by the game, good not seen yet, other
            "SharingHeldPct,SlipWiped,SlipUnseen,SlipOther," +
            // sharing (2026-12-18): export/transfer trucks waiting to get in (the only ones the jam rule counts), and how
            // often the jam rule before 1.4.1 (all trucks) would have put the station at the cap
            "SharingSteerableWaitingAvg,SharingSpillOldRulePct," +
            // the whole city this hour (same on every row): exports that chose a cargo station / somewhere else / failed,
            // where the others went (outside connection at the map edge, warehouse, other) with their km, and their load
            "CityExportsToStations,CityExportsElsewhere,CityExportsFailed,CityElsewhereOutside,CityElsewhereOutsideKm," +
            "CityElsewhereWarehouse,CityElsewhereWarehouseKm,CityElsewhereOther,CityElsewhereLoadAvg";

        private void FinishHour()
        {
            var rows = m_Hour.Where(p => EntityManager.Exists(p.Key) && EntityManager.HasComponent<CargoTransportStation>(p.Key)).ToList();
            if (rows.Count == 0) return;
            UpdateKinds();
            double n = m_HourSamples;
            double allIncoming = rows.Sum(p => (double)p.Value.Sum.m_Incoming);
            string real = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            string game = m_HourKey.ToString("yyyy-MM-dd HH:00", CultureInfo.InvariantCulture);
            string city = TrafficReportStore.CurrentCity ?? "";
            var lines = new List<string>();
            var log = new List<string>();
            CargoChoiceSystem.Choices cityElse = Choice(Entity.Null);
            int cityToStations = m_HourChoices.Where(kv => kv.Key != Entity.Null).Sum(kv => kv.Value.m_Exports);
            foreach (KeyValuePair<Entity, StationHour> p in rows.OrderByDescending(p => p.Value.Sum.m_Incoming))
            {
                StationHour h = p.Value;
                TruckCounts c = h.Sum;
                Entity e = p.Key;
                string name = Name(e);
                string kind = Kind(e);
                string id = Id(e);
                string district = District(e);
                float3 pos = TryGet(e, out Transform tr) ? tr.m_Position : float3.zero;
                int maxVehicles = -1;
                if (TryGet(e, out PrefabRef pr) && TryGet(pr.m_Prefab, out TransportCompanyData tcd)) maxVehicles = tcd.m_MaxTransports;
                double ss = Math.Max(1, h.Samples);

                double heading = c.m_Incoming / n;
                double share = allIncoming > 0 ? 100.0 * c.m_Incoming / allIncoming : 0;
                double exporting = (c.m_Incoming - c.m_IncomingBuying - c.m_IncomingTransfer) / n;
                double exportLoad = c.m_ExportLoadN > 0 ? (double)c.m_ExportLoad / c.m_ExportLoadN : -1;
                double buyingLoad = c.m_BuyingLoadN > 0 ? (double)c.m_BuyingLoad / c.m_BuyingLoadN : -1;
                double tripMin = c.m_Arrivals > 0 ? c.m_TripMinutes / c.m_Arrivals : -1;
                double tripKm = c.m_Arrivals > 0 ? c.m_TripKm / c.m_Arrivals : -1;
                double exportTripMin = c.m_ExportArrivals > 0 ? c.m_ExportTripMinutes / c.m_ExportArrivals : -1;
                double plannedKm = c.m_PlannedN > 0 ? c.m_PlannedKm / c.m_PlannedN : -1;
                double plannedDur = c.m_PlannedN > 0 ? c.m_PlannedDuration / c.m_PlannedN : -1;
                double actualPerPlanned = c.m_PlannedDuration > 0 ? c.m_PlannedTripMinutes / c.m_PlannedDuration : -1;
                double nearestPct = c.m_NewExportsCompared > 0 ? 100.0 * c.m_NewExportsNearest / c.m_NewExportsCompared : -1;
                double extraKm = c.m_NewExportsCompared > 0 ? c.m_ExtraKm / c.m_NewExportsCompared : -1;
                CargoChoiceSystem.Choices ch = Choice(e);
                m_HourTrimmed.TryGetValue(e, out CargoTripLimitSystem.Trimmed trim);
                double choiceCost = ch.m_Exports > 0 ? ch.m_ExportCost / ch.m_Exports : -1;
                double choiceKm = ch.m_Exports > 0 ? ch.m_ExportKm / ch.m_Exports : -1;
                double trOutCost = ch.m_TransfersOut > 0 ? ch.m_TransferOutCost / ch.m_TransfersOut : -1;
                double trOutKm = ch.m_TransfersOut > 0 ? ch.m_TransferOutKm / ch.m_TransfersOut : -1;
                double trOutRoad = ch.m_TransfersOut > 0 ? 100.0 * ch.m_TransfersOutRoadOnly / ch.m_TransfersOut : -1;
                double trInRoad = ch.m_TransfersIn > 0 ? 100.0 * ch.m_TransfersInRoadOnly / ch.m_TransfersIn : -1;

                double efficiencyPct = h.EfficiencySamples > 0 ? 100.0 * h.EfficiencySum / h.EfficiencySamples : -1;
                double busy = h.BusySamples > 0 ? 100.0 * h.BusySum / h.BusySamples : -1;
                double allOut = h.BusySamples > 0 ? 100.0 * h.AllOutSamples / h.BusySamples : -1;
                double owned = h.OwnedSum / ss;
                double ownOut = c.m_OwnOut / n, ownBack = c.m_OwnReturning / n;
                double ownOutMin = c.m_OwnOutLegs > 0 ? c.m_OwnOutMinutes / c.m_OwnOutLegs : -1;
                double ownOutKm = c.m_OwnOutLegs > 0 ? c.m_OwnOutKm / c.m_OwnOutLegs : -1;
                double ownRoundMin = c.m_OwnRoundTrips > 0 ? c.m_OwnRoundMinutes / c.m_OwnRoundTrips : -1;

                double closed = 100.0 * h.ClosedSamples / ss;
                double full = h.FillSamples > 0 ? 100.0 * h.FillSum / h.FillSamples : -1;
                double sell = h.SellSamples > 0 ? h.SellSum / h.SellSamples : -1;
                // The two station terms of the export choice, from the hour's averages (fullness from total storage;
                // the game uses the stored amount of the exported resource).
                double fullnessTerm = full >= 0 ? -kFullnessWeight * (1.0 - full / 100.0) : -1;
                double sellTerm = sell >= 0 && exportLoad >= 0 ? sell * exportLoad * 0.01 : -1;

                lines.Add(string.Join(",", new[]
                {
                    real, game, Csv(city), m_HourRunId, m_HourMode, id, Csv(name), kind, Csv(district), Csv(Street(e)), Signed(pos.x), Signed(pos.z), F(h.Samples),
                    F(heading, 1), F(share, 1), F(exporting, 1), F(c.m_IncomingBuying / n, 1), F(c.m_IncomingTransfer / n, 1),
                    F(exportLoad, 0), F(buyingLoad, 0), F(c.m_QueuedAtGate / n, 1), F(h.QueuedAtGateMax), F(c.m_QueuedAtGateExport / n, 1), F(c.m_QueuedAtGateBuying / n, 1),
                    F(c.m_Arrivals), F(tripMin, 1), F(tripKm, 2), F(c.m_ExportArrivals), F(exportTripMin, 1),
                    F(plannedKm, 2), F(plannedDur, 1), F(actualPerPlanned, 3),
                    F(c.m_Switched), F(c.m_NewExports), F(nearestPct, 0), F(extraKm, 2), F(c.m_NewExportsToClosed),
                    F(ch.m_Exports), F(choiceCost, 1), F(choiceKm, 2), full >= 0 ? Num(fullnessTerm, 0) : "", F(sellTerm, 1),
                    F(ch.m_TransfersOut), F(trOutCost, 1), F(trOutKm, 2), F(trOutRoad, 0), F(ch.m_TransfersOutFailed),
                    F(ch.m_PartnerStation), F(ch.m_PartnerOutside), F(ch.m_PartnerOther), F(ch.m_Sending), F(ch.m_Receiving),
                    F(ch.m_TransfersIn), F(trInRoad, 0),
                    F(maxVehicles), F(h.Available / ss, 1), F(efficiencyPct, 0), F(owned, 1), F(busy, 0), F(allOut, 0),
                    F(ownOut, 1), F(c.m_OwnOutDelivery / n, 1), F(c.m_OwnOutTransfer / n, 1), F(ownBack, 1),
                    F(Math.Max(0, owned - ownOut - ownBack), 1), F(c.m_OwnStopped / n, 1),
                    F(c.m_OwnDispatched), F(ownOutMin, 1), F(ownOutKm, 2), F(c.m_OwnRoundTrips), F(ownRoundMin, 1),
                    F(h.Waiting / ss, 1), F(h.WaitingMax), F(Math.Max(0, h.WaitingFirst)), F(h.WaitingLast),
                    F(h.WaitingDelivery / ss, 1), F(h.WaitingTransfer / ss, 1), F(h.WaitingExport / ss, 1), F(h.WaitingOther / ss, 1),
                    F(closed, 0), F(h.Transfers / ss, 1), F(full, 0), F(sell, 2), F(100.0 * h.StopsActiveSamples / ss, 0), h.HasRenter ? "1" : "0",
                    F(trim.m_Trips), trim.m_Returned.ToString(CultureInfo.InvariantCulture), trim.m_Dropped.ToString(CultureInfo.InvariantCulture),
                    F(h.SharePenaltySum / ss, 1),
                    F(h.WaitSamples > 0 ? h.WaitSum / h.WaitSamples : -1, 0), F(h.Intake, 0), F(h.MinutesPerKm, 0),
                    F(h.PressureSamples > 0 ? h.OnHighwaySum / h.PressureSamples : -1, 1),
                    F(h.PressureSamples > 0 ? h.BlockedSum / h.PressureSamples : -1, 1),
                    F(h.PressureSamples > 0 ? h.LongStoppedSum / h.PressureSamples : -1, 1),
                    F(h.PressureSamples > 0 ? 100.0 * h.SpillSamples / h.PressureSamples : -1, 0),
                    F(h.TermAvg, 1), F(h.TermMin, 1), F(h.GoodsCovered), F(h.GoodsReached),
                    F(c.m_QueuedOnAccess / n, 1), F(h.QueuedOnAccessMax), F(c.m_QueuedOnAccessExport / n, 1),
                    F(trim.m_DropEvents), trim.m_DropEvents > 0 ? trim.m_DropStockMax.ToString(CultureInfo.InvariantCulture) : "-1",
                    trim.m_DropEvents > 0 ? trim.m_Space.ToString(CultureInfo.InvariantCulture) : "-1",
                    F(h.TermSmall, 1), F(ch.m_Exports > 0 ? ch.m_ExportLoad / ch.m_Exports : -1, 0), F(ch.m_TermN > 0 ? ch.m_TermSum / ch.m_TermN : -1, 1),
                    F(ch.m_PricedN), F(ch.m_PricedN > 0 ? ch.m_PricedMeantSum / ch.m_PricedN : -1, 1),
                    F(ch.m_PricedN > 0 ? ch.m_PricedTermSum / ch.m_PricedN : -1, 1),
                    F(ch.m_PricedN > 0 ? 100.0 * ch.m_PricedUnderHalf / ch.m_PricedN : -1, 0),
                    F(ch.m_PricedN > 0 ? 100.0 * ch.m_PricedFarOver / ch.m_PricedN : -1, 0),
                    F(ch.m_HoldChecks > 0 ? 100.0 * ch.m_HoldOk / ch.m_HoldChecks : -1, 1), F(ch.m_SlipWiped), F(ch.m_SlipUnseen), F(ch.m_SlipOther),
                    F(h.PressureSamples > 0 ? h.SteerWaitingSum / h.PressureSamples : -1, 1),
                    F(h.PressureSamples > 0 ? 100.0 * h.SpillOldRuleSamples / h.PressureSamples : -1, 0),
                    F(cityToStations), F(cityElse.m_Exports), F(cityElse.m_ExportsFailed),
                    F(cityElse.m_ElseOutside), F(cityElse.m_ElseOutside > 0 ? cityElse.m_ElseOutsideKm / cityElse.m_ElseOutside : -1, 1),
                    F(cityElse.m_ElseWarehouse), F(cityElse.m_ElseWarehouse > 0 ? cityElse.m_ElseWarehouseKm / cityElse.m_ElseWarehouse : -1, 1),
                    F(cityElse.m_ElseOther), F(cityElse.m_Exports > 0 ? cityElse.m_ExportLoad / cityElse.m_Exports : -1, 0),
                }));

                if (!Logger.DetailOn) continue;
                var sb = new StringBuilder();
                string street = Street(e);
                sb.AppendFormat(CultureInfo.InvariantCulture, "{0} [{1}{2}] ({3}) at x {4}, z {5}{6}: ", name, id,
                    district.Length > 0 ? ", " + district : "", kind, Signed(pos.x), Signed(pos.z), street.Length > 0 ? ", entrance on " + street : "");
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "IN {0:0}% of trucks, {1:0.0} heading (export {2:0.0} load {3}, buying {4:0.0} load {5}, transfer {6:0.0}), " +
                    "{7:0.0} at gate (max {8}), {11:0.0} stopped on the last 2 km (max {12}); {9} arrived{10}; ",
                    share, heading, exporting, Opt(exportLoad, 0), c.m_IncomingBuying / n, Opt(buyingLoad, 0), c.m_IncomingTransfer / n,
                    c.m_QueuedAtGate / n, h.QueuedAtGateMax, c.m_Arrivals,
                    tripMin >= 0 ? string.Format(CultureInfo.InvariantCulture, " in {0:0} min avg ({1:0.0} km straight, planned {2} km)", tripMin, tripKm, Opt(plannedKm, 1)) : "",
                    c.m_QueuedOnAccess / n, h.QueuedOnAccessMax);
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "CHOICE {0} new exports, {1} picked the nearest open station, +{2} km vs nearest, {3} to a closed one; " +
                    "{4} route choices seen, cost {5}, {6} km; terms: fullness {7}, sell {8}; ",
                    c.m_NewExports, nearestPct >= 0 ? F(nearestPct, 0) + "%" : "n/a", Opt(extraKm, 2), c.m_NewExportsToClosed,
                    ch.m_Exports, Opt(choiceCost, 0), Opt(choiceKm, 1), full >= 0 ? Num(fullnessTerm, 0) : "n/a", Opt(sellTerm, 1));
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "TRANSFERS chosen here {0} (cost {1}, {2} km, road only {3}, failed {4}; partner station {5}, outside {6}, other {7}; " +
                    "sending {8}, receiving {9}), chosen by others with this station {10} (road only {11}); ",
                    ch.m_TransfersOut, Opt(trOutCost, 0), Opt(trOutKm, 1), trOutRoad >= 0 ? F(trOutRoad, 0) + "%" : "n/a", ch.m_TransfersOutFailed,
                    ch.m_PartnerStation, ch.m_PartnerOutside, ch.m_PartnerOther, ch.m_Sending, ch.m_Receiving,
                    ch.m_TransfersIn, trInRoad >= 0 ? F(trInRoad, 0) + "%" : "n/a");
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "OWN trucks {0:0.0} usable of {1} (eff {2}), {3:0.0} owned: {4:0.0} out (delivery {5:0.0}, transfer {6:0.0}), " +
                    "{7:0.0} returning, {8:0.0} not on road, {9:0.0} stopped; {10} sent, out leg {11} min ({12} km), {13} round trips {14} min; ",
                    h.Available / ss, maxVehicles, efficiencyPct >= 0 ? F(efficiencyPct, 0) + "%" : "n/a", owned, ownOut,
                    c.m_OwnOutDelivery / n, c.m_OwnOutTransfer / n, ownBack, Math.Max(0, owned - ownOut - ownBack), c.m_OwnStopped / n,
                    c.m_OwnDispatched, Opt(ownOutMin, 0), Opt(ownOutKm, 1), c.m_OwnRoundTrips, Opt(ownRoundMin, 0));
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "BACKLOG {0:0} avg ({1} -> {2}, max {3}; delivery {4:0}, transfer {5:0}, export {6:0}, other {7:0}), closed to exports {8:0}%, sharing extra cost {11:0.0}, trip limit removed {12} trips ({13} units back, {14} did not fit{15}), full {9}, sell cost {10}",
                    h.Waiting / ss, Math.Max(0, h.WaitingFirst), h.WaitingLast, h.WaitingMax, h.WaitingDelivery / ss, h.WaitingTransfer / ss,
                    h.WaitingExport / ss, h.WaitingOther / ss, closed, full >= 0 ? F(full, 0) + "%" : "n/a", Opt(sell, 2), h.SharePenaltySum / ss, trim.m_Trips, trim.m_Returned, trim.m_Dropped,
                    trim.m_DropEvents > 0 ? string.Format(CultureInfo.InvariantCulture, " in {0} trips: stock reached {1}, return cap {2}", trim.m_DropEvents, trim.m_DropStockMax, trim.m_Space) : "");
                log.Add(sb.ToString());
            }
            Append(lines);

            var top = rows.OrderByDescending(p => p.Value.Sum.m_Incoming).First();
            double topShare = allIncoming > 0 ? 100.0 * top.Value.Sum.m_Incoming / allIncoming : 0;
            int choices = rows.Sum(p => Choice(p.Key).m_Exports);
            CargoChoiceSystem.Choices cityChoices = Choice(Entity.Null);
            int compared = rows.Sum(p => p.Value.Sum.m_NewExportsCompared);
            int nearest = rows.Sum(p => p.Value.Sum.m_NewExportsNearest);
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Cargo hour {0}: {1} stations, {2:0.0} trucks heading to them on average; busiest {3} [{5}] takes {4:0}%; " +
                "{6} closed to exports most of the hour; export choices: {7} to cargo stations, {8} elsewhere (load {14}, {15} km; map edge {16} at {17} km, warehouses {18} at {19} km, other {20}), {9} failed " +
                "(no route between existing places {11}, no start {12}, no destination {13}); " +
                "new exports that picked the nearest open station {10}.",
                game, rows.Count, allIncoming / n, Name(top.Key), topShare, Id(top.Key),
                rows.Count(p => p.Value.ClosedSamples * 2 > Math.Max(1, p.Value.Samples)),
                choices, cityChoices.m_Exports, cityChoices.m_ExportsFailed,
                compared > 0 ? F(100.0 * nearest / compared, 0) + "% of " + compared : "n/a",
                cityChoices.m_FailedNoRoute, cityChoices.m_FailedNoStart, cityChoices.m_FailedNoEnd,
                Opt(cityChoices.m_Exports > 0 ? cityChoices.m_ExportLoad / cityChoices.m_Exports : -1, 0),
                Opt(cityChoices.m_Exports > 0 ? cityChoices.m_ExportKm / cityChoices.m_Exports : -1, 1),
                cityChoices.m_ElseOutside, Opt(cityChoices.m_ElseOutside > 0 ? cityChoices.m_ElseOutsideKm / cityChoices.m_ElseOutside : -1, 1),
                cityChoices.m_ElseWarehouse, Opt(cityChoices.m_ElseWarehouse > 0 ? cityChoices.m_ElseWarehouseKm / cityChoices.m_ElseWarehouse : -1, 1),
                cityChoices.m_ElseOther));
            foreach (string line in log) Logger.Info("  Cargo: " + line);

            // Where the storage transfers go: the busiest routes between a cargo station and another storage.
            if (m_HourPairs.Count > 0)
            {
                var parts = new List<string>();
                foreach (var kv in m_HourPairs.OrderByDescending(p => p.Value.m_Count).Take(12))
                {
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} -> {1}: {2} ({3:0.0} km, road only {4:0}%)",
                        Describe(kv.Key.m_From), Describe(kv.Key.m_To), kv.Value.m_Count, kv.Value.m_Km / kv.Value.m_Count,
                        100.0 * kv.Value.m_RoadOnly / kv.Value.m_Count));
                }
                Logger.Info($"  Cargo transfers {game} (top routes, goods from -> to): " + string.Join("; ", parts));
            }
        }

        /// <summary>A storage in the log: name and id, and what it is when it is not a cargo station.</summary>
        private string Describe(Entity e)
        {
            if (e == Entity.Null || !EntityManager.Exists(e)) return "?";
            string what = EntityManager.HasComponent<CargoTransportStation>(e) ? ""
                : EntityManager.HasComponent<Game.Objects.OutsideConnection>(e) ? " (outside connection)" : " (warehouse / company)";
            return $"{Name(e)} [{Id(e)}]{what}";
        }

        /// <summary>Train, harbour or airport: from the transport stops the station owns (stops may sit one or two
        /// levels below the building).</summary>
        private void UpdateKinds()
        {
            using (NativeArray<Entity> stops = m_StopQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity stop in stops)
                {
                    string kind = EntityManager.HasComponent<TrainStop>(stop) ? "train"
                        : EntityManager.HasComponent<ShipStop>(stop) ? "ship" : "air";
                    Entity e = stop;
                    for (int depth = 0; depth < 4 && EntityManager.HasComponent<Owner>(e); depth++)
                    {
                        e = EntityManager.GetComponentData<Owner>(e).m_Owner;
                        if (e == Entity.Null) break;
                        if (EntityManager.HasComponent<CargoTransportStation>(e))
                        {
                            if (!m_Kinds.TryGetValue(e, out string had) || had == kind) m_Kinds[e] = kind;
                            else if (!had.Contains(kind)) m_Kinds[e] = had + "+" + kind;
                            break;
                        }
                    }
                }
            }
        }

        private string Name(Entity e) => TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(e)) ?? "";

        private string Kind(Entity e) => m_Kinds.TryGetValue(e, out string k) ? k : "other";

        /// <summary>The street the station's entrance is on (its road edge's named street), or "".</summary>
        private string Street(Entity e)
        {
            if (!TryGet(e, out Building b) || b.m_RoadEdge == Entity.Null) return "";
            if (TryGet(b.m_RoadEdge, out Aggregated a) && a.m_Aggregate != Entity.Null && EntityManager.Exists(a.m_Aggregate))
            {
                return TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(a.m_Aggregate)) ?? "";
            }
            return "";
        }

        private string District(Entity e)
        {
            if (TryGet(e, out CurrentDistrict cd) && cd.m_District != Entity.Null && EntityManager.Exists(cd.m_District))
            {
                return TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(cd.m_District)) ?? "";
            }
            return "";
        }

        private string DistrictSuffix(Entity e)
        {
            string d = District(e);
            return d.Length > 0 ? " in " + d : "";
        }

        private static void Append(List<string> lines)
        {
            if (lines.Count == 0) return;
            string path = CargoPath;
            try
            {
                Directory.CreateDirectory(TrafficReportStore.Directory_);
                bool otherHeader = File.Exists(path) && File.ReadLines(path).FirstOrDefault() != Header;
                if (File.Exists(path) && (otherHeader || new FileInfo(path).Length > kMaxFileBytes))
                {
                    // Keep each older file: they hold earlier runs (a new column set or a full file starts afresh).
                    string old = Path.Combine(Path.GetDirectoryName(path) ?? "",
                        "cargo-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".old.csv");
                    File.Move(path, old);
                    Logger.Info($"Cargo report: columns changed, previous file kept as {Path.GetFileName(old)}.");
                }
                bool writeHeader = !File.Exists(path);
                using (var w = new StreamWriter(path, append: true, Encoding.UTF8))
                {
                    if (writeHeader) w.WriteLine(Header);
                    foreach (string line in lines) w.WriteLine(line);
                }
            }
            catch (Exception e)
            {
                Logger.Warn($"Cargo report: could not write {path}: {e.Message}");
            }
        }

        /// <summary>Non-negative value; -1 means "not measured".</summary>
        private static string F(double v, int decimals) => v < 0 ? "-1" : Num(v, decimals);

        /// <summary>Any value, also negative.</summary>
        private static string Num(double v, int decimals) =>
            v.ToString(decimals == 0 ? "0" : "0." + new string('0', decimals), CultureInfo.InvariantCulture);

        private static string Opt(double v, int decimals) => v < 0 ? "n/a" : Num(v, decimals);

        private static string F(int v) => v.ToString(CultureInfo.InvariantCulture);

        private bool TryGet<T>(Entity e, out T value) where T : unmanaged, IComponentData
        {
            if (e != Entity.Null && EntityManager.Exists(e) && EntityManager.HasComponent<T>(e))
            {
                value = EntityManager.GetComponentData<T>(e);
                return true;
            }
            value = default;
            return false;
        }

        /// <summary>Map coordinate in metres (can be negative).</summary>
        private static string Signed(float v) => Math.Round(v).ToString("0", CultureInfo.InvariantCulture);

        /// <summary>Same "index:version" form as the bottleneck log.</summary>
        private static string Id(Entity e) => e.Index.ToString(CultureInfo.InvariantCulture) + ":" + e.Version.ToString(CultureInfo.InvariantCulture);

        private static string Csv(string s)
        {
            if (s == null) return "";
            return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
        }
    }
}
