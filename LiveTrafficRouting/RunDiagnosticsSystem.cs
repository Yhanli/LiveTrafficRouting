using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using Game.City;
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
using Aggregated = Game.Net.Aggregated;
using Ambulance = Game.Vehicles.Ambulance;
using Bicycle = Game.Vehicles.Bicycle;
using Blocker = Game.Vehicles.Blocker;
using BlockerType = Game.Vehicles.BlockerType;
using Building = Game.Buildings.Building;
using Car = Game.Vehicles.Car;
using CarCurrentLane = Game.Vehicles.CarCurrentLane;
using CarLane = Game.Net.CarLane;
using CarLaneData = Game.Prefabs.CarLaneData;
using CarTypes = Game.Vehicles.CarTypes;
using CargoTransport = Game.Vehicles.CargoTransport;
using CargoTransportFlags = Game.Vehicles.CargoTransportFlags;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using CommercialCompany = Game.Companies.CommercialCompany;
using OfficeCompany = Game.Companies.OfficeCompany;
using Citizen = Game.Citizens.Citizen;
using CurrentTransport = Game.Citizens.CurrentTransport;
using CitizenLeisure = Game.Citizens.Leisure;
using Curve = Game.Net.Curve;
using DeliveryTruck = Game.Vehicles.DeliveryTruck;
using DeliveryTruckFlags = Game.Vehicles.DeliveryTruckFlags;
using Edge = Game.Net.Edge;
using FireEngine = Game.Vehicles.FireEngine;
using GarbageTruck = Game.Vehicles.GarbageTruck;
using Hearse = Game.Vehicles.Hearse;
using IndustrialCompany = Game.Companies.IndustrialCompany;
using IndustrialProcessData = Game.Prefabs.IndustrialProcessData;
using InvolvedInAccident = Game.Events.InvolvedInAccident;
using AccidentSite = Game.Events.AccidentSite;
using LeisureState = Game.Citizens.LeisureState;
using LeisureTravelMethod = Game.Citizens.LeisureTravelMethod;
using MaintenanceVehicle = Game.Vehicles.MaintenanceVehicle;
using MasterLane = Game.Net.MasterLane;
using Moving = Game.Objects.Moving;
using OutsideConnection = Game.Objects.OutsideConnection;
using Owner = Game.Common.Owner;
using Passenger = Game.Vehicles.Passenger;
using PathFlags = Game.Pathfind.PathFlags;
using PathOwner = Game.Pathfind.PathOwner;
using PersonalCar = Game.Vehicles.PersonalCar;
using PersonalCarFlags = Game.Vehicles.PersonalCarFlags;
using Household = Game.Citizens.Household;
using HouseholdFlags = Game.Citizens.HouseholdFlags;
using HouseholdMember = Game.Citizens.HouseholdMember;
using MovingAway = Game.Agents.MovingAway;
using PoliceCar = Game.Vehicles.PoliceCar;
using PostVan = Game.Vehicles.PostVan;
using PrefabRef = Game.Prefabs.PrefabRef;
using PrisonerTransport = Game.Vehicles.PrisonerTransport;
using ProcessingCompany = Game.Companies.ProcessingCompany;
using PublicTransport = Game.Vehicles.PublicTransport;
using PublicTransportFlags = Game.Vehicles.PublicTransportFlags;
using Resident = Game.Creatures.Resident;
using Resource = Game.Economy.Resource;
using Resources = Game.Economy.Resources;
using Road = Game.Net.Road;
using StorageCompany = Game.Companies.StorageCompany;
using StorageCompanyData = Game.Prefabs.StorageCompanyData;
using StorageLimitData = Game.Companies.StorageLimitData;
using Target = Game.Common.Target;
using Taxi = Game.Vehicles.Taxi;
using Transform = Game.Objects.Transform;
using TravelPurpose = Game.Citizens.TravelPurpose;
using TripPurpose = Game.Citizens.Purpose;
using WorkVehicle = Game.Vehicles.WorkVehicle;

namespace LiveTrafficRouting
{
    /// <summary>
    /// Run diagnostics (measurement only, changes nothing in the game). Answers "is this run comparable with that one?"
    /// and "did trips actually get better?", which the hourly traffic snapshot can't:
    /// <list type="bullet">
    /// <item>Run fingerprint at the start of every run: game and mod version, active mods, city size, road network size,
    /// lanes that ban vehicle types (game 1.7.0+), which vehicle types head to cargo stations. Written to
    /// <c>runs.csv</c> and compared with the city's previous run (a mismatch is logged as a warning).</item>
    /// <item>Per game hour in <c>diagnostics.csv</c>: finished road trips by vehicle kind, by trip purpose and by
    /// city / to outside / outside traffic (count, minutes, straight-line km, share of time queued); the vehicle mix
    /// on the road (count, queued, speed, waiting for a route); accidents; failed routes by reason; the game's city
    /// statistics (population, jobs, tourists, transit passengers, cargo); leisure (game 1.7.0's leisure statistics
    /// and travel method); warehouses' fill and companies out of an input.</item>
    /// </list>
    /// Trips: every road vehicle is watched every 256 frames (~1.4 game minutes). A trip starts when a vehicle is first
    /// seen moving and ends when it leaves the road (parks, enters a building, is removed) or, for vehicles other than
    /// personal cars, when its target changes (a bus's next stop, a service vehicle's next job). Trips already under way
    /// when watching starts are left out. Only while the "Statistics panel" setting is on.
    /// </summary>
    public partial class RunDiagnosticsSystem : GameSystemBase
    {
        private const int kInterval = 256;
        private const double kMinutesPerFrame = 1440.0 / 262144.0;
        private const long kMaxFileBytes = 20L * 1024 * 1024;

        // Vehicle kinds.
        internal const int kKinds = 15;
        private static readonly string[] s_KindNames =
        {
            "Car", "Taxi", "Bus", "Truck", "CargoVehicle", "Garbage", "Post", "Police", "Fire", "Ambulance", "Hearse",
            "Maintenance", "WorkVehicle", "Prisoner", "Other",
        };
        // Trip classes: inside the city, heading to an outside connection, outside traffic the game spawns (through
        // traffic and outside deliveries, the "dummy traffic" flag).
        private const int kClasses = 3;
        private static readonly string[] s_ClassNames = { "City", "ToOutside", "OutsideTraffic" };
        // Personal car trip purposes (same groups as the traffic report).
        private const int kPurposes = 5;
        private static readonly string[] s_PurposeNames = { "Commute", "Home", "Shop", "Leisure", "OtherPurpose" };
        // Personal car origin, from the driver's (keeper's) household: living here (moved in), arriving (spawned at an
        // outside connection, on the way to a new home, not yet moved in), moving away, commuter, tourist, no household
        // (outside traffic the game spawns, or the keeper is gone). Arrivals, commuters and tourists come in from the
        // map edge.
        internal const int kOrigins = 6;
        internal static readonly string[] s_OriginNames = { "Resident", "Arriving", "MovingAway", "Commuter", "Tourist", "NoHousehold" };

        // Stats layout (doubles, summed over the hour).
        // Per kind and sample: [0] on the road, [1] queued, [2] speed / limit, [3] waiting for a route, [4] in an accident.
        private const int kSampleFields = 5;
        // Per kind finished trips: [0] trips, [1] minutes, [2] straight km, [3] queued share (0..1) summed.
        private const int kTripFields = 4;
        private const int kSampleBase = 0;
        private const int kTripBase = kSampleBase + kKinds * kSampleFields;
        private const int kPurposeBase = kTripBase + kKinds * kTripFields;          // personal cars in the city by purpose
        private const int kClassBase = kPurposeBase + kPurposes * kTripFields;       // personal cars by class
        private const int kTruckClassBase = kClassBase + kClasses * kTripFields;     // delivery trucks by class
        private const int kOriginSampleBase = kTruckClassBase + kClasses * kTripFields; // personal cars on the road by origin
        private const int kOriginTripBase = kOriginSampleBase + kOrigins;               // personal car trips by origin
        private const int kStatCount = kOriginTripBase + kOrigins * kTripFields;

        private struct Trip
        {
            public Entity m_Target;
            public float3 m_StartPos;
            public float3 m_LastPos;
            public uint m_First;
            public uint m_Last;
            public ushort m_Samples;
            public ushort m_Queued;
            public byte m_Kind;
            public byte m_Class;
            public byte m_Purpose;
            public byte m_Origin;
            public bool m_Fresh;
        }

        /// <summary>Trip purpose groups: 0 commute, 1 going home, 2 shopping, 3 leisure, 4 other/unknown.</summary>
        private static int PurposeGroup(TripPurpose purpose)
        {
            switch (purpose)
            {
                case TripPurpose.GoingToWork:
                case TripPurpose.GoingToSchool:
                case TripPurpose.Working:
                case TripPurpose.Studying:
                    return 0;
                case TripPurpose.GoingHome:
                    return 1;
                case TripPurpose.Shopping:
                    return 2;
                case TripPurpose.Leisure:
                case TripPurpose.Relaxing:
                case TripPurpose.Sightseeing:
                case TripPurpose.VisitAttractions:
                case TripPurpose.Traveling:
                    return 3;
                default:
                    return 4;
            }
        }

        [BurstCompile]
        private struct SampleJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<Moving> m_MovingType;
            [ReadOnly] public ComponentTypeHandle<CarCurrentLane> m_CurrentLaneType;
            [ReadOnly] public ComponentTypeHandle<Transform> m_TransformType;
            [ReadOnly] public ComponentTypeHandle<Blocker> m_BlockerType;
            [ReadOnly] public ComponentTypeHandle<Target> m_TargetType;
            [ReadOnly] public ComponentTypeHandle<PathOwner> m_PathOwnerType;
            [ReadOnly] public ComponentTypeHandle<InvolvedInAccident> m_AccidentType;
            [ReadOnly] public ComponentTypeHandle<PersonalCar> m_PersonalCarType;
            [ReadOnly] public ComponentTypeHandle<Taxi> m_TaxiType;
            [ReadOnly] public ComponentTypeHandle<PublicTransport> m_PublicTransportType;
            [ReadOnly] public ComponentTypeHandle<DeliveryTruck> m_DeliveryTruckType;
            [ReadOnly] public ComponentTypeHandle<CargoTransport> m_CargoTransportType;
            [ReadOnly] public ComponentTypeHandle<GarbageTruck> m_GarbageType;
            [ReadOnly] public ComponentTypeHandle<PostVan> m_PostType;
            [ReadOnly] public ComponentTypeHandle<PoliceCar> m_PoliceType;
            [ReadOnly] public ComponentTypeHandle<FireEngine> m_FireType;
            [ReadOnly] public ComponentTypeHandle<Ambulance> m_AmbulanceType;
            [ReadOnly] public ComponentTypeHandle<Hearse> m_HearseType;
            [ReadOnly] public ComponentTypeHandle<MaintenanceVehicle> m_MaintenanceType;
            [ReadOnly] public ComponentTypeHandle<WorkVehicle> m_WorkType;
            [ReadOnly] public ComponentTypeHandle<PrisonerTransport> m_PrisonerType;
            [ReadOnly] public ComponentLookup<CarLane> m_CarLaneData;
            [ReadOnly] public ComponentLookup<OutsideConnection> m_OutsideData;
            [ReadOnly] public BufferLookup<Passenger> m_PassengerData;
            [ReadOnly] public ComponentLookup<Resident> m_ResidentData;
            [ReadOnly] public ComponentLookup<TravelPurpose> m_PurposeData;
            [ReadOnly] public ComponentLookup<HouseholdMember> m_MemberData;
            [ReadOnly] public ComponentLookup<Household> m_HouseholdData;
            [ReadOnly] public ComponentLookup<MovingAway> m_MovingAwayData;
            public NativeParallelHashMap<Entity, Trip> m_Trips;
            public NativeArray<double> m_Stats;
            public uint m_Frame;
            public bool m_FirstSample;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<Moving> movings = chunk.GetNativeArray(ref m_MovingType);
                NativeArray<CarCurrentLane> lanes = chunk.GetNativeArray(ref m_CurrentLaneType);
                NativeArray<Transform> transforms = chunk.GetNativeArray(ref m_TransformType);
                NativeArray<Blocker> blockers = chunk.GetNativeArray(ref m_BlockerType);
                NativeArray<Target> targets = chunk.GetNativeArray(ref m_TargetType);
                NativeArray<PathOwner> owners = chunk.GetNativeArray(ref m_PathOwnerType);
                bool accidentChunk = chunk.Has(ref m_AccidentType);

                NativeArray<PersonalCar> personals = chunk.GetNativeArray(ref m_PersonalCarType);
                NativeArray<PublicTransport> transports = chunk.GetNativeArray(ref m_PublicTransportType);
                NativeArray<DeliveryTruck> trucks = chunk.GetNativeArray(ref m_DeliveryTruckType);
                NativeArray<CargoTransport> cargos = chunk.GetNativeArray(ref m_CargoTransportType);
                int kind = chunk.Has(ref m_TaxiType) ? 1
                    : personals.Length != 0 ? 0
                    : transports.Length != 0 ? 2
                    : trucks.Length != 0 ? 3
                    : cargos.Length != 0 ? 4
                    : chunk.Has(ref m_GarbageType) ? 5
                    : chunk.Has(ref m_PostType) ? 6
                    : chunk.Has(ref m_PoliceType) ? 7
                    : chunk.Has(ref m_FireType) ? 8
                    : chunk.Has(ref m_AmbulanceType) ? 9
                    : chunk.Has(ref m_HearseType) ? 10
                    : chunk.Has(ref m_MaintenanceType) ? 11
                    : chunk.Has(ref m_WorkType) ? 12
                    : chunk.Has(ref m_PrisonerType) ? 13 : 14;

                for (int i = 0; i < entities.Length; i++)
                {
                    if (!m_CarLaneData.TryGetComponent(lanes[i].m_Lane, out CarLane lane)) continue; // not on a road
                    Entity vehicle = entities[i];
                    float speed = math.length(movings[i].m_Velocity);
                    bool queued = blockers.Length != 0 && blockers[i].m_Type == BlockerType.Continuing &&
                                  blockers[i].m_Blocker != Entity.Null && speed < 1f;
                    int s = kSampleBase + kind * kSampleFields;
                    m_Stats[s] += 1;
                    if (queued) m_Stats[s + 1] += 1;
                    m_Stats[s + 2] += math.saturate(speed / math.max(1f, lane.m_SpeedLimit));
                    if (owners.Length != 0 && (owners[i].m_State & PathFlags.Pending) != 0) m_Stats[s + 3] += 1;
                    if (accidentChunk) m_Stats[s + 4] += 1;

                    Entity target = targets.Length != 0 ? targets[i].m_Target : Entity.Null;
                    bool dummy = kind == 0 ? (personals[i].m_State & PersonalCarFlags.DummyTraffic) != 0
                        : kind == 2 ? (transports[i].m_State & PublicTransportFlags.DummyTraffic) != 0
                        : kind == 3 ? (trucks[i].m_State & DeliveryTruckFlags.DummyTraffic) != 0
                        : kind == 4 && (cargos[i].m_State & CargoTransportFlags.DummyTraffic) != 0;
                    byte cls = (byte)(dummy ? 2 : m_OutsideData.HasComponent(target) ? 1 : 0);
                    float3 pos = transforms[i].m_Position;

                    if (m_Trips.TryGetValue(vehicle, out Trip trip))
                    {
                        // Personal cars: one trip from leaving to parking. Others: a new target is a new leg.
                        if (kind != 0 && trip.m_Target != target)
                        {
                            Finish(trip);
                            trip = Start(vehicle, target, pos, kind, cls, true, Entity.Null);
                        }
                        trip.m_Last = m_Frame;
                        trip.m_LastPos = pos;
                        trip.m_Samples++;
                        if (queued) trip.m_Queued++;
                        m_Trips[vehicle] = trip;
                    }
                    else
                    {
                        trip = Start(vehicle, target, pos, kind, cls, !m_FirstSample,
                            kind == 0 ? personals[i].m_Keeper : Entity.Null);
                        if (queued) trip.m_Queued++;
                        m_Trips[vehicle] = trip;
                    }
                    if (kind == 0) m_Stats[kOriginSampleBase + trip.m_Origin] += 1;
                }
            }

            private Trip Start(Entity vehicle, Entity target, float3 pos, int kind, byte cls, bool fresh, Entity keeper)
            {
                byte origin = (byte)(kind == 0 ? Origin(keeper, m_MemberData, m_HouseholdData, m_MovingAwayData) : kOrigins - 1);
                byte purpose = 4;
                if (kind == 0 && m_PassengerData.TryGetBuffer(vehicle, out DynamicBuffer<Passenger> passengers))
                {
                    for (int k = 0; k < passengers.Length; k++)
                    {
                        if (m_ResidentData.TryGetComponent(passengers[k].m_Passenger, out Resident resident) &&
                            m_PurposeData.TryGetComponent(resident.m_Citizen, out TravelPurpose p))
                        {
                            purpose = (byte)PurposeGroup(p.m_Purpose);
                            break;
                        }
                    }
                }
                return new Trip
                {
                    m_Target = target, m_StartPos = pos, m_LastPos = pos, m_First = m_Frame, m_Last = m_Frame, m_Samples = 1,
                    m_Kind = (byte)kind, m_Class = cls, m_Purpose = purpose, m_Origin = origin, m_Fresh = fresh,
                };
            }

            private void Finish(Trip trip) => AddTrip(m_Stats, trip);
        }

        /// <summary>Origin group of a citizen (see s_OriginNames).</summary>
        private static int Origin(Entity citizen, ComponentLookup<HouseholdMember> members, ComponentLookup<Household> households,
            ComponentLookup<MovingAway> movingAways)
        {
            if (!members.TryGetComponent(citizen, out HouseholdMember member) ||
                !households.TryGetComponent(member.m_Household, out Household household)) return kOrigins - 1;
            if ((household.m_Flags & HouseholdFlags.Tourist) != 0) return 4;
            if ((household.m_Flags & HouseholdFlags.Commuter) != 0) return 3;
            if (movingAways.HasComponent(member.m_Household)) return 2;
            return (household.m_Flags & HouseholdFlags.MovedIn) != 0 ? 0 : 1;
        }

        /// <summary>Adds a finished trip to the hour (only trips seen from their start).</summary>
        private static void AddTrip(NativeArray<double> stats, Trip trip)
        {
            if (!trip.m_Fresh) return;
            // The vehicle appeared between the previous sample and m_First and left between m_Last and the next one:
            // on average one interval more than we saw.
            double minutes = (trip.m_Last - trip.m_First + kInterval) * kMinutesPerFrame;
            double km = math.distance(trip.m_StartPos.xz, trip.m_LastPos.xz) / 1000.0;
            double queued = trip.m_Samples > 0 ? (double)trip.m_Queued / trip.m_Samples : 0;
            AddTo(stats, kTripBase + trip.m_Kind * kTripFields, minutes, km, queued);
            if (trip.m_Kind == 0)
            {
                AddTo(stats, kClassBase + trip.m_Class * kTripFields, minutes, km, queued);
                if (trip.m_Class == 0) AddTo(stats, kPurposeBase + trip.m_Purpose * kTripFields, minutes, km, queued);
                AddTo(stats, kOriginTripBase + trip.m_Origin * kTripFields, minutes, km, queued);
            }
            else if (trip.m_Kind == 3)
            {
                AddTo(stats, kTruckClassBase + trip.m_Class * kTripFields, minutes, km, queued);
            }
        }

        private static void AddTo(NativeArray<double> stats, int at, double minutes, double km, double queued)
        {
            stats[at] += 1;
            stats[at + 1] += minutes;
            stats[at + 2] += km;
            stats[at + 3] += queued;
        }

        /// <summary>Vehicles not seen this sample have left the road: their trip is over.</summary>
        [BurstCompile]
        private struct FinishVanishedJob : IJob
        {
            public NativeParallelHashMap<Entity, Trip> m_Trips;
            public NativeArray<double> m_Stats;
            public uint m_Frame;

            public void Execute()
            {
                NativeArray<Entity> keys = m_Trips.GetKeyArray(Allocator.Temp);
                for (int i = 0; i < keys.Length; i++)
                {
                    Trip trip = m_Trips[keys[i]];
                    if (trip.m_Last == m_Frame) continue;
                    m_Trips.Remove(keys[i]);
                    AddTrip(m_Stats, trip);
                }
                keys.Dispose();
            }
        }

        private SimulationSystem m_SimulationSystem;
        private TimeSystem m_TimeSystem;
        private NameSystem m_NameSystem;
        private CityStatisticsSystem m_CityStatistics;
        private CityLeisureStatisticsSystem m_LeisureStatistics;
        private DespawnCounterSystem m_DespawnSystem;
        private EntityQuery m_VehicleQuery;
        private EntityQuery m_AccidentQuery;
        private EntityQuery m_LeisureQuery;
        private EntityQuery m_WarehouseQuery;
        private EntityQuery m_CompanyQuery;
        private EntityQuery m_CarLaneQuery;
        private EntityQuery m_RoadQuery;
        private EntityQuery m_BuildingQuery;
        private EntityQuery m_TargetQuery;
        private EntityQuery m_TravellingQuery;
        private EntityQuery m_TherePurposeQuery;
        private EntityQuery m_LeisureSeekerQuery;
        private EntityQuery m_CommercialQuery;
        private EntityQuery m_IndustrialQuery;
        private EntityQuery m_OfficeQuery;

        private EntityTypeHandle m_EntityType;
        private ComponentTypeHandle<Moving> m_MovingType;
        private ComponentTypeHandle<CarCurrentLane> m_CurrentLaneType;
        private ComponentTypeHandle<Transform> m_TransformType;
        private ComponentTypeHandle<Blocker> m_BlockerType;
        private ComponentTypeHandle<Target> m_TargetType;
        private ComponentTypeHandle<PathOwner> m_PathOwnerType;
        private ComponentTypeHandle<InvolvedInAccident> m_AccidentType;
        private ComponentTypeHandle<PersonalCar> m_PersonalCarType;
        private ComponentTypeHandle<Taxi> m_TaxiType;
        private ComponentTypeHandle<PublicTransport> m_PublicTransportType;
        private ComponentTypeHandle<DeliveryTruck> m_DeliveryTruckType;
        private ComponentTypeHandle<CargoTransport> m_CargoTransportType;
        private ComponentTypeHandle<GarbageTruck> m_GarbageType;
        private ComponentTypeHandle<PostVan> m_PostType;
        private ComponentTypeHandle<PoliceCar> m_PoliceType;
        private ComponentTypeHandle<FireEngine> m_FireType;
        private ComponentTypeHandle<Ambulance> m_AmbulanceType;
        private ComponentTypeHandle<Hearse> m_HearseType;
        private ComponentTypeHandle<MaintenanceVehicle> m_MaintenanceType;
        private ComponentTypeHandle<WorkVehicle> m_WorkType;
        private ComponentTypeHandle<PrisonerTransport> m_PrisonerType;
        private ComponentLookup<CarLane> m_CarLaneData;
        private ComponentLookup<OutsideConnection> m_OutsideData;
        private BufferLookup<Passenger> m_PassengerData;
        private ComponentLookup<Resident> m_ResidentData;
        private ComponentLookup<TravelPurpose> m_PurposeData;
        private ComponentLookup<HouseholdMember> m_MemberData;
        private ComponentLookup<Household> m_HouseholdData;
        private ComponentLookup<MovingAway> m_MovingAwayData;

        private NativeParallelHashMap<Entity, Trip> m_Trips;
        private NativeArray<double> m_Stats;
        private JobHandle m_LastJob;
        private bool m_Watching;

        private DateTime m_HourKey = DateTime.MinValue;
        private bool m_HourPartial = true;
        private int m_HourSamples;
        private string m_HourRunId = "";
        private string m_HourMode = "";
        private string m_FingerprintRunId = "";
        private DateTime m_RunStart = DateTime.MinValue;
        private double m_AccidentSites;
        private int m_NewAccidents;
        private uint m_LastAccidentFrame;
        private int[] m_LastVisits;
        private readonly int[] m_Reasons = new int[DespawnCounterSystem.kReasonCount];

        public override int GetUpdateInterval(SystemUpdatePhase phase) => kInterval;

        private static string DiagnosticsPath => Path.Combine(TrafficReportStore.Directory_, "diagnostics.csv");
        private static string RunsPath => Path.Combine(TrafficReportStore.Directory_, "runs.csv");

        protected override void OnCreate()
        {
            base.OnCreate();
            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_TimeSystem = World.GetOrCreateSystemManaged<TimeSystem>();
            m_NameSystem = World.GetOrCreateSystemManaged<NameSystem>();
            m_CityStatistics = World.GetOrCreateSystemManaged<CityStatisticsSystem>();
            m_LeisureStatistics = World.GetOrCreateSystemManaged<CityLeisureStatisticsSystem>();
            m_DespawnSystem = World.GetOrCreateSystemManaged<DespawnCounterSystem>();

            m_VehicleQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Car>(), ComponentType.ReadOnly<Moving>(),
                    ComponentType.ReadOnly<CarCurrentLane>(), ComponentType.ReadOnly<Transform>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Game.Objects.Unspawned>(), ComponentType.ReadOnly<Bicycle>(),
                },
            });
            m_AccidentQuery = GetEntityQuery(ComponentType.ReadOnly<AccidentSite>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_LeisureQuery = GetEntityQuery(ComponentType.ReadOnly<LeisureState>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_WarehouseQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Resources>() },
                None = new[]
                {
                    ComponentType.ReadOnly<CargoTransportStation>(), ComponentType.ReadOnly<OutsideConnection>(),
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                },
            });
            m_CompanyQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ProcessingCompany>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Resources>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_CarLaneQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CarLane>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<MasterLane>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            m_RoadQuery = GetEntityQuery(ComponentType.ReadOnly<Road>(), ComponentType.ReadOnly<Edge>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_BuildingQuery = GetEntityQuery(ComponentType.ReadOnly<Building>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_TargetQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>(), ComponentType.ReadOnly<Target>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Bicycle>() },
            });

            // People by trip purpose: on their way (a creature exists: CurrentTransport) or at the place.
            m_TravellingQuery = GetEntityQuery(ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<TravelPurpose>(),
                ComponentType.ReadOnly<CurrentTransport>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_TherePurposeQuery = GetEntityQuery(ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<TravelPurpose>(),
                ComponentType.Exclude<CurrentTransport>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            // Citizens who want to go out (the game's Leisure component), whatever they are doing now.
            m_LeisureSeekerQuery = GetEntityQuery(ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<CitizenLeisure>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_CommercialQuery = GetEntityQuery(ComponentType.ReadOnly<CommercialCompany>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_IndustrialQuery = GetEntityQuery(ComponentType.ReadOnly<IndustrialCompany>(), ComponentType.Exclude<OfficeCompany>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_OfficeQuery = GetEntityQuery(ComponentType.ReadOnly<OfficeCompany>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());

            m_EntityType = GetEntityTypeHandle();
            m_MovingType = GetComponentTypeHandle<Moving>(true);
            m_CurrentLaneType = GetComponentTypeHandle<CarCurrentLane>(true);
            m_TransformType = GetComponentTypeHandle<Transform>(true);
            m_BlockerType = GetComponentTypeHandle<Blocker>(true);
            m_TargetType = GetComponentTypeHandle<Target>(true);
            m_PathOwnerType = GetComponentTypeHandle<PathOwner>(true);
            m_AccidentType = GetComponentTypeHandle<InvolvedInAccident>(true);
            m_PersonalCarType = GetComponentTypeHandle<PersonalCar>(true);
            m_TaxiType = GetComponentTypeHandle<Taxi>(true);
            m_PublicTransportType = GetComponentTypeHandle<PublicTransport>(true);
            m_DeliveryTruckType = GetComponentTypeHandle<DeliveryTruck>(true);
            m_CargoTransportType = GetComponentTypeHandle<CargoTransport>(true);
            m_GarbageType = GetComponentTypeHandle<GarbageTruck>(true);
            m_PostType = GetComponentTypeHandle<PostVan>(true);
            m_PoliceType = GetComponentTypeHandle<PoliceCar>(true);
            m_FireType = GetComponentTypeHandle<FireEngine>(true);
            m_AmbulanceType = GetComponentTypeHandle<Ambulance>(true);
            m_HearseType = GetComponentTypeHandle<Hearse>(true);
            m_MaintenanceType = GetComponentTypeHandle<MaintenanceVehicle>(true);
            m_WorkType = GetComponentTypeHandle<WorkVehicle>(true);
            m_PrisonerType = GetComponentTypeHandle<PrisonerTransport>(true);
            m_CarLaneData = GetComponentLookup<CarLane>(true);
            m_OutsideData = GetComponentLookup<OutsideConnection>(true);
            m_PassengerData = GetBufferLookup<Passenger>(true);
            m_ResidentData = GetComponentLookup<Resident>(true);
            m_PurposeData = GetComponentLookup<TravelPurpose>(true);
            m_MemberData = GetComponentLookup<HouseholdMember>(true);
            m_HouseholdData = GetComponentLookup<Household>(true);
            m_MovingAwayData = GetComponentLookup<MovingAway>(true);

            m_Trips = new NativeParallelHashMap<Entity, Trip>(16384, Allocator.Persistent);
            m_Stats = new NativeArray<double>(kStatCount, Allocator.Persistent);
            Logger.Info("RunDiagnosticsSystem created.");
        }

        protected override void OnDestroy()
        {
            m_LastJob.Complete();
            m_Trips.Dispose();
            m_Stats.Dispose();
            base.OnDestroy();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Reset();
            // The run id of the previous game is still published until the report starts a new run: not this one.
            m_FingerprintRunId = TrafficReportStore.CurrentRunId ?? "";
            m_LastVisits = null;
            m_LastAccidentFrame = 0;
        }

        private void Reset()
        {
            m_LastJob.Complete();
            m_Watching = false;
            m_Trips.Clear();
            for (int i = 0; i < m_Stats.Length; i++) m_Stats[i] = 0;
            m_HourKey = DateTime.MinValue;
            m_HourPartial = true;
            m_HourSamples = 0;
            m_AccidentSites = 0;
            m_NewAccidents = 0;
        }

        protected override void OnUpdate()
        {
            LiveTrafficSettings settings = Mod.Settings;
            if (settings != null && !settings.ShowStatistics)
            {
                if (m_Watching) Reset();
                return;
            }

            // 1. The sample scheduled last time had a whole interval to finish.
            m_LastJob.Complete();
            uint frame = m_SimulationSystem.frameIndex;
            if (m_Watching) m_HourSamples++;
            SampleAccidents(frame);

            // 2. New game hour: write the previous one (not the first, which began before we watched).
            DateTime now = m_TimeSystem.GetCurrentDateTime();
            DateTime hourKey = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
            if (hourKey != m_HourKey)
            {
                if (m_HourKey != DateTime.MinValue && !m_HourPartial && m_HourSamples > 0) FinishHour();
                else
                {
                    m_DespawnSystem.HarvestReasons(m_Reasons);
                    ReadVisits(out _);
                }
                m_HourPartial = m_HourKey == DateTime.MinValue;
                m_HourKey = hourKey;
                m_HourSamples = 0;
                for (int i = 0; i < m_Stats.Length; i++) m_Stats[i] = 0;
                m_AccidentSites = 0;
                m_NewAccidents = 0;
            }
            string runId = TrafficReportStore.CurrentRunId ?? "";
            string mode = settings == null || settings.IsActive ? "Live" : "Native";
            if (m_HourSamples > 0 && (runId != m_HourRunId || mode != m_HourMode)) m_HourPartial = true;
            m_HourRunId = runId;
            m_HourMode = mode;

            // 3. A new run: record what it runs on.
            if (runId.Length > 0 && runId != m_FingerprintRunId)
            {
                m_FingerprintRunId = runId;
                m_RunStart = now;
                try { WriteFingerprint(runId, mode, settings, now); }
                catch (Exception e) { Logger.Warn($"Run diagnostics: fingerprint failed: {e.Message}"); }
            }

            // 4. Schedule the next sample.
            m_EntityType.Update(this);
            m_MovingType.Update(this);
            m_CurrentLaneType.Update(this);
            m_TransformType.Update(this);
            m_BlockerType.Update(this);
            m_TargetType.Update(this);
            m_PathOwnerType.Update(this);
            m_AccidentType.Update(this);
            m_PersonalCarType.Update(this);
            m_TaxiType.Update(this);
            m_PublicTransportType.Update(this);
            m_DeliveryTruckType.Update(this);
            m_CargoTransportType.Update(this);
            m_GarbageType.Update(this);
            m_PostType.Update(this);
            m_PoliceType.Update(this);
            m_FireType.Update(this);
            m_AmbulanceType.Update(this);
            m_HearseType.Update(this);
            m_MaintenanceType.Update(this);
            m_WorkType.Update(this);
            m_PrisonerType.Update(this);
            m_CarLaneData.Update(this);
            m_OutsideData.Update(this);
            m_PassengerData.Update(this);
            m_ResidentData.Update(this);
            m_PurposeData.Update(this);
            m_MemberData.Update(this);
            m_HouseholdData.Update(this);
            m_MovingAwayData.Update(this);

            JobHandle handle = new SampleJob
            {
                m_EntityType = m_EntityType,
                m_MovingType = m_MovingType,
                m_CurrentLaneType = m_CurrentLaneType,
                m_TransformType = m_TransformType,
                m_BlockerType = m_BlockerType,
                m_TargetType = m_TargetType,
                m_PathOwnerType = m_PathOwnerType,
                m_AccidentType = m_AccidentType,
                m_PersonalCarType = m_PersonalCarType,
                m_TaxiType = m_TaxiType,
                m_PublicTransportType = m_PublicTransportType,
                m_DeliveryTruckType = m_DeliveryTruckType,
                m_CargoTransportType = m_CargoTransportType,
                m_GarbageType = m_GarbageType,
                m_PostType = m_PostType,
                m_PoliceType = m_PoliceType,
                m_FireType = m_FireType,
                m_AmbulanceType = m_AmbulanceType,
                m_HearseType = m_HearseType,
                m_MaintenanceType = m_MaintenanceType,
                m_WorkType = m_WorkType,
                m_PrisonerType = m_PrisonerType,
                m_CarLaneData = m_CarLaneData,
                m_OutsideData = m_OutsideData,
                m_PassengerData = m_PassengerData,
                m_ResidentData = m_ResidentData,
                m_PurposeData = m_PurposeData,
                m_MemberData = m_MemberData,
                m_HouseholdData = m_HouseholdData,
                m_MovingAwayData = m_MovingAwayData,
                m_Trips = m_Trips,
                m_Stats = m_Stats,
                m_Frame = frame,
                m_FirstSample = !m_Watching,
            }.Schedule(m_VehicleQuery, Dependency);
            handle = new FinishVanishedJob { m_Trips = m_Trips, m_Stats = m_Stats, m_Frame = frame }.Schedule(handle);
            m_LastJob = handle;
            Dependency = handle;
            m_Watching = true;
        }

        private void SampleAccidents(uint frame)
        {
            using (NativeArray<AccidentSite> sites = m_AccidentQuery.ToComponentDataArray<AccidentSite>(Allocator.Temp))
            {
                m_AccidentSites += sites.Length;
                for (int i = 0; i < sites.Length; i++)
                {
                    if (m_LastAccidentFrame != 0 && sites[i].m_CreationFrame > m_LastAccidentFrame) m_NewAccidents++;
                }
            }
            m_LastAccidentFrame = frame;
        }

        /// <summary>Leisure visits since the last call (the game's counters run from load), by category.</summary>
        private int[] ReadVisits(out bool ok)
        {
            ok = false;
            var delta = new int[3];
            try
            {
                NativeArray<int> visits = m_LeisureStatistics.visits;
                int[] now = new int[visits.Length];
                for (int i = 0; i < visits.Length; i++) now[i] = visits[i];
                if (m_LastVisits != null && m_LastVisits.Length == now.Length)
                {
                    for (int i = 0; i < Math.Min(3, now.Length); i++) delta[i] = Math.Max(0, now[i] - m_LastVisits[i]);
                    ok = true;
                }
                m_LastVisits = now;
            }
            catch (Exception e)
            {
                Logger.Warn($"Run diagnostics: leisure statistics not readable: {e.Message}");
            }
            return delta;
        }

        private static readonly (string Name, StatisticType Type)[] s_CityStats =
        {
            ("Population", StatisticType.Population), ("Households", StatisticType.HouseholdCount),
            ("Workers", StatisticType.WorkerCount), ("Unemployed", StatisticType.Unemployed),
            ("Homeless", StatisticType.HomelessCount), ("Tourists", StatisticType.TouristCount),
            ("MovedIn", StatisticType.CitizensMovedIn), ("MovedAway", StatisticType.CitizensMovedAway),
            ("Births", StatisticType.BirthRate), ("Deaths", StatisticType.DeathRate),
            // Company counts and trade are stored per resource by the game (read 0 without a parameter): counted
            // below from the company entities instead.
            ("LodgingUsed", StatisticType.LodgingUsed),
            ("PassengersBus", StatisticType.PassengerCountBus), ("PassengersTram", StatisticType.PassengerCountTram),
            ("PassengersSubway", StatisticType.PassengerCountSubway), ("PassengersTrain", StatisticType.PassengerCountTrain),
            ("PassengersTaxi", StatisticType.PassengerCountTaxi), ("PassengersAirplane", StatisticType.PassengerCountAirplane),
            ("PassengersShip", StatisticType.PassengerCountShip), ("PassengersFerry", StatisticType.PassengerCountFerry),
            ("CargoTruck", StatisticType.CargoCountTruck), ("CargoTrain", StatisticType.CargoCountTrain),
            ("CargoShip", StatisticType.CargoCountShip), ("CargoAirplane", StatisticType.CargoCountAirplane),
            ("Money", StatisticType.Money),
        };

        private void FinishHour()
        {
            var cols = new List<KeyValuePair<string, string>>();
            void Add(string name, string value) => cols.Add(new KeyValuePair<string, string>(name, value));
            double n = Math.Max(1, m_HourSamples);
            string game = m_HourKey.ToString("yyyy-MM-dd HH:00", CultureInfo.InvariantCulture);

            Add("RealTime", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            Add("GameTime", game);
            Add("City", Csv(TrafficReportStore.CurrentCity ?? ""));
            Add("RunId", m_HourRunId);
            Add("Mode", m_HourMode);
            Add("GameVersion", Csv(GameVersion()));
            Add("ModVersion", Mod.Version);
            Add("HoursIntoRun", m_RunStart == DateTime.MinValue ? "-1" : F((m_HourKey - m_RunStart).TotalHours, 1));
            Add("Samples", F(m_HourSamples, 0));

            // Vehicle mix on the road and finished trips, by kind.
            for (int k = 0; k < kKinds; k++)
            {
                string kn = s_KindNames[k];
                int s = kSampleBase + k * kSampleFields;
                double on = m_Stats[s];
                Add(kn + "OnRoadAvg", F(on / n, 1));
                Add(kn + "QueuedPct", F(on > 0 ? 100.0 * m_Stats[s + 1] / on : -1, 1));
                Add(kn + "SpeedPct", F(on > 0 ? 100.0 * m_Stats[s + 2] / on : -1, 1));
                Add(kn + "WaitingRouteAvg", F(m_Stats[s + 3] / n, 2));
                Add(kn + "InAccidentAvg", F(m_Stats[s + 4] / n, 2));
                AddTripCols(Add, kn, kTripBase + k * kTripFields);
            }
            for (int c = 0; c < kClasses; c++) AddTripCols(Add, "Car" + s_ClassNames[c], kClassBase + c * kTripFields);
            for (int p = 0; p < kPurposes; p++) AddTripCols(Add, "CarCity" + s_PurposeNames[p], kPurposeBase + p * kTripFields);
            for (int c = 0; c < kClasses; c++) AddTripCols(Add, "Truck" + s_ClassNames[c], kTruckClassBase + c * kTripFields);
            for (int o = 0; o < kOrigins; o++)
            {
                Add("Car" + s_OriginNames[o] + "OnRoadAvg", F(m_Stats[kOriginSampleBase + o] / n, 1));
                AddTripCols(Add, "Car" + s_OriginNames[o], kOriginTripBase + o * kTripFields);
            }
            AddOpenTrips(Add, out string openText);

            // Accidents.
            Add("AccidentSitesAvg", F(m_AccidentSites / n, 2));
            Add("AccidentsNew", F(m_NewAccidents, 0));

            // Failed routes by reason (vehicles removed after a failed route; personal cars have no reason record).
            m_DespawnSystem.HarvestReasons(m_Reasons);
            Add("FailedRemovedNoRecord", F(m_Reasons[0], 0));
            Add("FailedRemovedUnknown", F(m_Reasons[1], 0));
            Add("FailedRemovedNoRoute", F(m_Reasons[2], 0));
            Add("FailedRemovedNoStart", F(m_Reasons[3], 0));
            Add("FailedRemovedNoEnd", F(m_Reasons[4], 0));

            // The game's city statistics (latest sample; it samples 32 times a game day).
            var cityValues = new Dictionary<string, long>();
            foreach (var st in s_CityStats)
            {
                long v;
                try { v = m_CityStatistics.GetStatisticValueLong(st.Type); }
                catch { v = -1; }
                cityValues[st.Name] = v;
                Add(st.Name, v.ToString(CultureInfo.InvariantCulture));
            }

            // Leisure (game 1.7.0+): visits this hour, venues / visitors / capacity now, by category; people at
            // leisure by how they travelled there.
            int[] visits = ReadVisits(out bool visitsOk);
            string[] cats = { "District", "PlayerBuilt", "Commercial" };
            for (int i = 0; i < 3; i++) Add("LeisureVisits" + cats[i], visitsOk ? F(visits[i], 0) : "-1");
            AddLeisureSnapshot(Add, cats);
            AddLeisureTravel(Add);

            AddPurposes(Add, out string purposeText);
            Add("CommercialCompanies", F(m_CommercialQuery.CalculateEntityCount(), 0));
            Add("IndustrialCompanies", F(m_IndustrialQuery.CalculateEntityCount(), 0));
            Add("OfficeCompanies", F(m_OfficeQuery.CalculateEntityCount(), 0));

            // Warehouses and companies.
            AddWarehouses(Add, out string warehouseText);
            AddCompanies(Add, out string companyText);

            WriteRow(cols);

            // Summary line.
            double carTrips = m_Stats[kTripBase], truckTrips = m_Stats[kTripBase + 3 * kTripFields];
            double carMin = carTrips > 0 ? m_Stats[kTripBase + 1] / carTrips : -1;
            double carKm = carTrips > 0 ? m_Stats[kTripBase + 2] / carTrips : -1;
            double truckMin = truckTrips > 0 ? m_Stats[kTripBase + 3 * kTripFields + 1] / truckTrips : -1;
            double outsideCars = m_Stats[kClassBase + 2 * kTripFields];
            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Diagnostics {0}: population {1}, car trips {2} ({3} min, {4} km straight; outside traffic {5}), truck trips {6} " +
                "({7} min), accidents {8} new / {9:0.0} open, failed-route removals {10} (no route {11}, no start {12}, no end {13}, " +
                "no record {14}), leisure visits {15}; {16}; {17}; {18}; {19}.",
                game, cityValues["Population"], carTrips, Opt(carMin, 1), Opt(carKm, 2), outsideCars, truckTrips, Opt(truckMin, 1),
                m_NewAccidents, m_AccidentSites / n, m_Reasons.Sum(), m_Reasons[2], m_Reasons[3], m_Reasons[4], m_Reasons[0],
                visitsOk ? visits.Sum().ToString(CultureInfo.InvariantCulture) : "n/a", warehouseText, companyText, openText, purposeText));
            if (Logger.DetailOn)
            {
                var parts = new List<string>();
                for (int k = 0; k < kKinds; k++)
                {
                    int s = kSampleBase + k * kSampleFields, t = kTripBase + k * kTripFields;
                    if (m_Stats[s] <= 0 && m_Stats[t] <= 0) continue;
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "{0} {1:0} on road ({2}% queued), {3} trips {4} min",
                        s_KindNames[k], m_Stats[s] / n, m_Stats[s] > 0 ? F(100.0 * m_Stats[s + 1] / m_Stats[s], 0) : "n/a",
                        m_Stats[t], m_Stats[t] > 0 ? F(m_Stats[t + 1] / m_Stats[t], 1) : "n/a"));
                }
                Logger.Info("  Diagnostics vehicles: " + string.Join("; ", parts));
            }
        }

        private void AddTripCols(Action<string, string> add, string prefix, int at)
        {
            double trips = m_Stats[at];
            add(prefix + "Trips", F(trips, 0));
            add(prefix + "TripMin", F(trips > 0 ? m_Stats[at + 1] / trips : -1, 2));
            add(prefix + "TripKm", F(trips > 0 ? m_Stats[at + 2] / trips : -1, 3));
            add(prefix + "TripQueuedPct", F(trips > 0 ? 100.0 * m_Stats[at + 3] / trips : -1, 1));
        }

        /// <summary>
        /// Trips still under way at the end of the hour, by kind: how many, their average age so far, how many are
        /// older than 1 and 2 hours, and how many were already under way when watching started (age unknown, a
        /// lower bound). Finished trips only include trips short enough to have ended; these show the rest, so
        /// on road ~= open trips, and finished-trip times can be judged (settled once few open trips are older than
        /// the run).
        /// </summary>
        private void AddOpenTrips(Action<string, string> add, out string text)
        {
            uint frame = m_SimulationSystem.frameIndex;
            var open = new int[kKinds];
            var age = new double[kKinds];
            var over60 = new int[kKinds];
            var over120 = new int[kKinds];
            var unseenStart = new int[kKinds];
            var originOpen = new int[kOrigins];
            var originAge = new double[kOrigins];
            var originOver120 = new int[kOrigins];
            using (NativeArray<Trip> trips = m_Trips.GetValueArray(Allocator.Temp))
            {
                for (int i = 0; i < trips.Length; i++)
                {
                    Trip t = trips[i];
                    int k = t.m_Kind;
                    double minutes = (frame - t.m_First) * kMinutesPerFrame;
                    open[k]++;
                    age[k] += minutes;
                    if (minutes > 60) over60[k]++;
                    if (minutes > 120) over120[k]++;
                    if (!t.m_Fresh) unseenStart[k]++;
                    if (k == 0)
                    {
                        originOpen[t.m_Origin]++;
                        originAge[t.m_Origin] += minutes;
                        if (minutes > 120) originOver120[t.m_Origin]++;
                    }
                }
            }
            for (int k = 0; k < kKinds; k++)
            {
                string kn = s_KindNames[k];
                add(kn + "OpenTrips", F(open[k], 0));
                add(kn + "OpenAgeMin", F(open[k] > 0 ? age[k] / open[k] : -1, 1));
                add(kn + "Open60Plus", F(over60[k], 0));
                add(kn + "Open120Plus", F(over120[k], 0));
                add(kn + "OpenStartUnseen", F(unseenStart[k], 0));
            }
            for (int o = 0; o < kOrigins; o++)
            {
                string on = "Car" + s_OriginNames[o];
                add(on + "OpenTrips", F(originOpen[o], 0));
                add(on + "OpenAgeMin", F(originOpen[o] > 0 ? originAge[o] / originOpen[o] : -1, 1));
                add(on + "Open120Plus", F(originOver120[o], 0));
            }
            text = string.Format(CultureInfo.InvariantCulture,
                "car trips under way {0} (avg {1} min so far, {2} over 1 h, {3} over 2 h, {4} started before watching; " +
                "residents {8}, arriving {9}, moving away {10}, commuters {11}, tourists {12}, no household {13}), trucks {5} ({6} min, {7} over 2 h)",
                open[0], open[0] > 0 ? F(age[0] / open[0], 0) : "n/a", over60[0], over120[0], unseenStart[0],
                open[3], open[3] > 0 ? F(age[3] / open[3], 0) : "n/a", over120[3],
                originOpen[0], originOpen[1], originOpen[2], originOpen[3], originOpen[4], originOpen[5]);
        }

        /// <summary>
        /// People by trip purpose (all travel modes), on their way or at the place, plus citizens who want to go out.
        /// Checks whether people go out for leisure at all, and the purpose mix behind the car counts.
        /// </summary>
        private void AddPurposes(Action<string, string> add, out string text)
        {
            string[] names = { "Commute", "AtWorkSchool", "Home", "Shop", "Leisure", "Other" };
            var travelling = new int[names.Length];
            var there = new int[names.Length];
            void Count(EntityQuery q, int[] into)
            {
                using (NativeArray<TravelPurpose> purposes = q.ToComponentDataArray<TravelPurpose>(Allocator.Temp))
                {
                    for (int i = 0; i < purposes.Length; i++) into[DetailGroup(purposes[i].m_Purpose)]++;
                }
            }
            Count(m_TravellingQuery, travelling);
            Count(m_TherePurposeQuery, there);
            // People on their way by origin, and arrivals by purpose (how many of the "going home" are new arrivals).
            var byOrigin = new int[kOrigins];
            int arrivingHome = 0;
            using (NativeArray<Entity> people = m_TravellingQuery.ToEntityArray(Allocator.Temp))
            {
                EntityManager em = EntityManager;
                for (int i = 0; i < people.Length; i++)
                {
                    int o = kOrigins - 1;
                    Entity hh = em.HasComponent<HouseholdMember>(people[i]) ? em.GetComponentData<HouseholdMember>(people[i]).m_Household : Entity.Null;
                    if (hh != Entity.Null && em.HasComponent<Household>(hh))
                    {
                        Household household = em.GetComponentData<Household>(hh);
                        o = (household.m_Flags & HouseholdFlags.Tourist) != 0 ? 4
                            : (household.m_Flags & HouseholdFlags.Commuter) != 0 ? 3
                            : em.HasComponent<MovingAway>(hh) ? 2
                            : (household.m_Flags & HouseholdFlags.MovedIn) != 0 ? 0 : 1;
                    }
                    byOrigin[o]++;
                    if (o == 1 && em.GetComponentData<TravelPurpose>(people[i]).m_Purpose == TripPurpose.GoingHome) arrivingHome++;
                }
            }
            for (int o = 0; o < kOrigins; o++) add("PeopleTravelling" + s_OriginNames[o], F(byOrigin[o], 0));
            add("PeopleArrivingGoingHome", F(arrivingHome, 0));
            for (int g = 0; g < names.Length; g++)
            {
                add("People" + names[g] + "Travelling", F(travelling[g], 0));
                add("People" + names[g] + "There", F(there[g], 0));
            }
            int seekers = m_LeisureSeekerQuery.CalculateEntityCount();
            add("PeopleWantingLeisure", F(seekers, 0));
            text = string.Format(CultureInfo.InvariantCulture,
                "people on their way: commute {0}, home {1}, shop {2}, leisure {3}, other {4}; at leisure places {5}; wanting to go out {6}; " +
                "on their way by origin: residents {7}, arriving {8}, moving away {9}, commuters {10}, tourists {11}, no household {12}",
                travelling[0], travelling[2], travelling[3], travelling[4], travelling[5], there[4], seekers,
                byOrigin[0], byOrigin[1], byOrigin[2], byOrigin[3], byOrigin[4], byOrigin[5]);
        }

        private static int DetailGroup(TripPurpose purpose)
        {
            switch (purpose)
            {
                case TripPurpose.GoingToWork:
                case TripPurpose.GoingToSchool:
                    return 0;
                case TripPurpose.Working:
                case TripPurpose.Studying:
                    return 1;
                case TripPurpose.GoingHome:
                    return 2;
                case TripPurpose.Shopping:
                    return 3;
                case TripPurpose.Leisure:
                case TripPurpose.Relaxing:
                case TripPurpose.Sightseeing:
                case TripPurpose.VisitAttractions:
                case TripPurpose.Traveling:
                    return 4;
                default:
                    return 5;
            }
        }

        private void AddLeisureSnapshot(Action<string, string> add, string[] cats)
        {
            int[] venues = { -1, -1, -1 }, visitors = { -1, -1, -1 }, capacity = { -1, -1, -1 };
            try
            {
                NativeArray<int> v = m_LeisureStatistics.venues, p = m_LeisureStatistics.visitors, c = m_LeisureStatistics.capacity;
                for (int i = 0; i < 3; i++)
                {
                    if (i < v.Length) venues[i] = v[i];
                    if (i < p.Length) visitors[i] = p[i];
                    if (i < c.Length) capacity[i] = c[i];
                }
            }
            catch (Exception e)
            {
                Logger.Warn($"Run diagnostics: leisure venues not readable: {e.Message}");
            }
            for (int i = 0; i < 3; i++)
            {
                add("LeisureVenues" + cats[i], F(venues[i], 0));
                add("LeisureVisitors" + cats[i], F(visitors[i], 0));
                add("LeisureCapacity" + cats[i], F(capacity[i], 0));
            }
        }

        private void AddLeisureTravel(Action<string, string> add)
        {
            var counts = new int[(int)LeisureTravelMethod.Count + 1];
            double distance = 0;
            int distanceN = 0;
            using (NativeArray<LeisureState> states = m_LeisureQuery.ToComponentDataArray<LeisureState>(Allocator.Temp))
            {
                for (int i = 0; i < states.Length; i++)
                {
                    int m = (int)states[i].m_TravelMethod;
                    counts[m >= 0 && m < counts.Length - 1 ? m : counts.Length - 1]++;
                    if (states[i].m_PendingTravelDistance > 0f)
                    {
                        distance += states[i].m_PendingTravelDistance;
                        distanceN++;
                    }
                }
                // LeisureState exists only for visitors of leisure (park) districts.
                add("ParkDistrictVisitors", F(states.Length, 0));
            }
            add("ParkVisitorsByWalk", F(counts[(int)LeisureTravelMethod.Walk], 0));
            add("ParkVisitorsByTransit", F(counts[(int)LeisureTravelMethod.PublicTransport], 0));
            add("ParkVisitorsByCar", F(counts[(int)LeisureTravelMethod.Car], 0));
            add("ParkVisitorsByBike", F(counts[(int)LeisureTravelMethod.Bicycle], 0));
            add("ParkVisitorsByUnknown", F(counts[(int)LeisureTravelMethod.Unknown], 0));
            add("ParkVisitorsPendingTravelKm", F(distanceN > 0 ? distance / distanceN / 1000.0 : -1, 2));
        }

        private void AddWarehouses(Action<string, string> add, out string text)
        {
            int count = 0, empty = 0, full = 0;
            double fillSum = 0;
            int fillN = 0;
            using (NativeArray<Entity> entities = m_WarehouseQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in entities)
                {
                    count++;
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                    if (!EntityManager.HasComponent<StorageCompanyData>(prefab) || !EntityManager.HasComponent<StorageLimitData>(prefab)) continue;
                    Resource stored = EntityManager.GetComponentData<StorageCompanyData>(prefab).m_StoredResources;
                    long limit = EntityManager.GetComponentData<StorageLimitData>(prefab).m_Limit;
                    if (limit <= 0) continue;
                    long amount = 0;
                    DynamicBuffer<Resources> res = EntityManager.GetBuffer<Resources>(e, true);
                    for (int k = 0; k < res.Length; k++) if ((res[k].m_Resource & stored) != Resource.NoResource) amount += res[k].m_Amount;
                    double fill = Math.Min(1.0, (double)amount / limit);
                    fillSum += fill;
                    fillN++;
                    if (fill < 0.05) empty++;
                    if (fill > 0.95) full++;
                }
            }
            double avg = fillN > 0 ? 100.0 * fillSum / fillN : -1;
            add("Warehouses", F(count, 0));
            add("WarehouseFillPct", F(avg, 1));
            add("WarehousesNearEmpty", F(empty, 0));
            add("WarehousesNearFull", F(full, 0));
            text = string.Format(CultureInfo.InvariantCulture, "warehouses {0} ({1} full avg, {2} near empty, {3} near full)",
                count, avg >= 0 ? F(avg, 0) + "%" : "n/a", empty, full);
        }

        /// <summary>Companies with an input resource at zero stock, split industrial / commercial (shops).</summary>
        private void AddCompanies(Action<string, string> add, out string text)
        {
            int industrial = 0, industrialShort = 0, commercial = 0, commercialShort = 0;
            using (NativeArray<Entity> entities = m_CompanyQuery.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity e in entities)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                    if (!EntityManager.HasComponent<IndustrialProcessData>(prefab)) continue;
                    IndustrialProcessData process = EntityManager.GetComponentData<IndustrialProcessData>(prefab);
                    bool isCommercial = EntityManager.HasComponent<CommercialCompany>(e);
                    bool isIndustrial = EntityManager.HasComponent<IndustrialCompany>(e);
                    if (!isCommercial && !isIndustrial) continue;
                    DynamicBuffer<Resources> res = EntityManager.GetBuffer<Resources>(e, true);
                    bool isShort = Empty(res, process.m_Input1.m_Resource) || Empty(res, process.m_Input2.m_Resource);
                    if (isCommercial)
                    {
                        commercial++;
                        if (isShort) commercialShort++;
                    }
                    else
                    {
                        industrial++;
                        if (isShort) industrialShort++;
                    }
                }
            }
            add("IndustrialProcessing", F(industrial, 0));
            add("IndustrialInputEmpty", F(industrialShort, 0));
            add("CommercialProcessing", F(commercial, 0));
            add("CommercialInputEmpty", F(commercialShort, 0));
            text = string.Format(CultureInfo.InvariantCulture, "companies with an empty input: industry {0} of {1}, shops {2} of {3}",
                industrialShort, industrial, commercialShort, commercial);
        }

        private static bool Empty(DynamicBuffer<Resources> res, Resource input)
        {
            if (input == Resource.NoResource) return false;
            for (int k = 0; k < res.Length; k++)
            {
                if (res[k].m_Resource == input) return res[k].m_Amount <= 0;
            }
            return true;
        }

        // ---------------------------------------------------------------- run fingerprint

        private static string GameVersion()
        {
            try { return Game.Version.current.fullVersion; }
            catch { return "?"; }
        }

        private static string ModList()
        {
            try
            {
                var names = new List<string>();
                foreach (var mod in Game.SceneFlow.GameManager.instance.modManager)
                {
                    if (mod == null || !mod.isLoaded) continue;
                    string full = mod.name ?? "";
                    // "Name, Version=1.2.3.4, Culture=..., PublicKeyToken=..." -> "Name 1.2.3.4"
                    string[] parts = full.Split(',');
                    string version = parts.Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("Version=", StringComparison.Ordinal));
                    names.Add(parts[0].Trim() + (version != null ? " " + version.Substring(8) : ""));
                }
                names.Sort(StringComparer.OrdinalIgnoreCase);
                return string.Join("; ", names.Distinct());
            }
            catch (Exception e)
            {
                return "? (" + e.Message + ")";
            }
        }

        internal const string RunsHeader =
            "RealTime,RunId,City,Mode,Settings,StartGameTime,GameVersion,ModVersion,Mods,Population,Households,Workers,Tourists," +
            "RoadPieces,CarLanes,CarLaneKm,Buildings,CargoStations,LanesBanningTrucks,LanesBanningCars,LanesWithAnyBan,BanStreets," +
            "ToCargoStationDeliveryTrucks,ToCargoStationCargoVehicles,ToCargoStationOther";

        private void WriteFingerprint(string runId, string mode, LiveTrafficSettings settings, DateTime now)
        {
            string city = TrafficReportStore.CurrentCity ?? "";
            string runSettings = settings != null ? settings.RunLabel() : "";
            long Stat(StatisticType t)
            {
                try { return m_CityStatistics.GetStatisticValueLong(t); }
                catch { return -1; }
            }

            // Road network size and lanes that ban vehicle types (by lane prefab, so only distinct prefabs are read).
            int lanes = 0, banTrucks = 0, banCars = 0, banAny = 0;
            double laneKm = 0;
            var banStreets = new Dictionary<string, int>();
            using (NativeArray<Entity> laneEntities = m_CarLaneQuery.ToEntityArray(Allocator.Temp))
            using (NativeArray<Curve> curves = m_CarLaneQuery.ToComponentDataArray<Curve>(Allocator.Temp))
            using (NativeArray<PrefabRef> prefabs = m_CarLaneQuery.ToComponentDataArray<PrefabRef>(Allocator.Temp))
            {
                lanes = laneEntities.Length;
                var banByPrefab = new Dictionary<Entity, CarTypes>();
                for (int i = 0; i < laneEntities.Length; i++)
                {
                    laneKm += curves[i].m_Length / 1000.0;
                    Entity prefab = prefabs[i].m_Prefab;
                    if (!banByPrefab.TryGetValue(prefab, out CarTypes ban))
                    {
                        ban = EntityManager.HasComponent<CarLaneData>(prefab) ? EntityManager.GetComponentData<CarLaneData>(prefab).m_RestrictedCarTypes : CarTypes.None;
                        banByPrefab[prefab] = ban;
                    }
                    if (ban == CarTypes.None) continue;
                    banAny++;
                    if ((ban & CarTypes.DeliveryTruck) != 0) banTrucks++;
                    if ((ban & CarTypes.PersonalCar) != 0) banCars++;
                    string street = StreetOf(laneEntities[i]);
                    if (street.Length > 0)
                    {
                        banStreets.TryGetValue(street, out int c);
                        banStreets[street] = c + 1;
                    }
                }
            }
            string banList = string.Join("; ", banStreets.OrderByDescending(p => p.Value).Take(10).Select(p => $"{p.Key} ({p.Value})"));

            // Which vehicle types head to cargo stations (the cargo report counts DeliveryTruck only).
            int toStationDelivery = 0, toStationCargo = 0, toStationOther = 0;
            using (NativeArray<Entity> cars = m_TargetQuery.ToEntityArray(Allocator.Temp))
            using (NativeArray<Target> targets = m_TargetQuery.ToComponentDataArray<Target>(Allocator.Temp))
            {
                for (int i = 0; i < cars.Length; i++)
                {
                    Entity t = targets[i].m_Target;
                    if (t == Entity.Null || !EntityManager.Exists(t) || !EntityManager.HasComponent<CargoTransportStation>(t)) continue;
                    if (EntityManager.HasComponent<DeliveryTruck>(cars[i])) toStationDelivery++;
                    else if (EntityManager.HasComponent<CargoTransport>(cars[i])) toStationCargo++;
                    else toStationOther++;
                }
            }
            int cargoStations = GetEntityQuery(ComponentType.ReadOnly<CargoTransportStation>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>()).CalculateEntityCount();

            var values = new[]
            {
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), runId, Csv(city), mode, Csv(runSettings),
                now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Csv(GameVersion()), Mod.Version, Csv(ModList()),
                Stat(StatisticType.Population).ToString(CultureInfo.InvariantCulture),
                Stat(StatisticType.HouseholdCount).ToString(CultureInfo.InvariantCulture),
                Stat(StatisticType.WorkerCount).ToString(CultureInfo.InvariantCulture),
                Stat(StatisticType.TouristCount).ToString(CultureInfo.InvariantCulture),
                F(m_RoadQuery.CalculateEntityCount(), 0), F(lanes, 0), F(laneKm, 1), F(m_BuildingQuery.CalculateEntityCount(), 0),
                F(cargoStations, 0), F(banTrucks, 0), F(banCars, 0), F(banAny, 0), Csv(banList),
                F(toStationDelivery, 0), F(toStationCargo, 0), F(toStationOther, 0),
            };

            // Compare with the city's previous run before adding this one.
            Dictionary<string, string> previous = LastRun(city);
            AppendCsv(RunsPath, RunsHeader, new List<string> { string.Join(",", values) }, "runs");

            Logger.Info(string.Format(CultureInfo.InvariantCulture,
                "Run fingerprint {0} [{1}]: game {2}, mod {3}, starts {4}; population {5}; {6} road pieces, {7} car lanes ({8:0} km), " +
                "{9} buildings, {10} cargo stations; lanes banning trucks {11}, cars {12}, any type {13}{14}; " +
                "vehicles heading to cargo stations: {15} delivery trucks, {16} cargo vehicles, {17} other.",
                runId, mode, GameVersion(), Mod.Version, values[5], values[9], values[13], lanes, laneKm, values[16], cargoStations,
                banTrucks, banCars, banAny, banList.Length > 0 ? " (" + banList + ")" : "", toStationDelivery, toStationCargo, toStationOther));
            Logger.Info("  Active mods: " + ModList());

            if (previous == null) return;
            var diffs = new List<string>();
            void Same(string col, string mine, Func<string, string, bool> equal = null)
            {
                if (!previous.TryGetValue(col, out string theirs)) return;
                theirs = Unquote(theirs);
                mine = Unquote(mine);
                bool eq = equal != null ? equal(mine, theirs) : mine == theirs;
                if (!eq) diffs.Add($"{col} {theirs} -> {mine}");
            }
            bool Near(string a, string b, double pct)
            {
                if (!double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
                    !double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double y)) return a == b;
                return Math.Abs(x - y) <= Math.Max(1.0, Math.Abs(y) * pct / 100.0);
            }
            Same("GameVersion", values[6]);
            Same("ModVersion", values[7]);
            Same("Mods", values[8]);
            Same("StartGameTime", values[5]);
            Same("RoadPieces", values[13], (a, b) => Near(a, b, 0.2));
            Same("CarLaneKm", values[15], (a, b) => Near(a, b, 0.2));
            Same("Buildings", values[16], (a, b) => Near(a, b, 1.0));
            Same("Population", values[9], (a, b) => Near(a, b, 2.0));
            if (diffs.Count > 0)
            {
                Logger.Warn($"Run fingerprint {runId}: differs from the previous run {previous["RunId"]} of this city: " +
                            string.Join("; ", diffs) + ". Results may not be comparable (same save, game version and mods needed).");
            }
            else
            {
                Logger.Info($"Run fingerprint {runId}: same save start, game version, mods and network as run {previous["RunId"]}.");
            }
        }

        private string StreetOf(Entity lane)
        {
            if (!EntityManager.HasComponent<Owner>(lane)) return "";
            Entity edge = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            if (edge == Entity.Null || !EntityManager.HasComponent<Aggregated>(edge)) return "";
            Entity agg = EntityManager.GetComponentData<Aggregated>(edge).m_Aggregate;
            if (agg == Entity.Null || !EntityManager.Exists(agg)) return "";
            return TrafficReportSystem.CleanName(m_NameSystem.GetRenderedLabelName(agg)) ?? "";
        }

        private static Dictionary<string, string> LastRun(string city)
        {
            try
            {
                if (!File.Exists(RunsPath)) return null;
                List<string> lines = File.ReadAllLines(RunsPath).ToList();
                if (lines.Count < 2) return null;
                List<string> header = TrafficCapture.SplitCsv(lines[0]);
                for (int i = lines.Count - 1; i >= 1; i--)
                {
                    List<string> cells = TrafficCapture.SplitCsv(lines[i]);
                    var row = new Dictionary<string, string>();
                    for (int k = 0; k < header.Count && k < cells.Count; k++) row[header[k]] = cells[k];
                    if (row.TryGetValue("City", out string c) && c == city) return row;
                }
            }
            catch (Exception e)
            {
                Logger.Warn($"Run diagnostics: could not read {RunsPath}: {e.Message}");
            }
            return null;
        }

        // ---------------------------------------------------------------- files

        private static void WriteRow(List<KeyValuePair<string, string>> cols)
        {
            string header = string.Join(",", cols.Select(c => c.Key));
            string line = string.Join(",", cols.Select(c => c.Value));
            AppendCsv(DiagnosticsPath, header, new List<string> { line }, "diagnostics");
        }

        private static void AppendCsv(string path, string header, List<string> lines, string stem)
        {
            try
            {
                Directory.CreateDirectory(TrafficReportStore.Directory_);
                bool otherHeader = File.Exists(path) && File.ReadLines(path).FirstOrDefault() != header;
                if (File.Exists(path) && (otherHeader || new FileInfo(path).Length > kMaxFileBytes))
                {
                    // Keep each older file: they hold earlier runs.
                    string old = Path.Combine(Path.GetDirectoryName(path) ?? "",
                        stem + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".old.csv");
                    File.Move(path, old);
                    Logger.Info($"Run diagnostics: {stem}.csv columns changed, previous file kept as {Path.GetFileName(old)}.");
                }
                bool writeHeader = !File.Exists(path);
                using (var w = new StreamWriter(path, append: true, Encoding.UTF8))
                {
                    if (writeHeader) w.WriteLine(header);
                    foreach (string l in lines) w.WriteLine(l);
                }
            }
            catch (Exception e)
            {
                Logger.Warn($"Run diagnostics: could not write {path}: {e.Message}");
            }
        }

        private static string F(double v, int decimals) =>
            v < 0 ? "-1" : v.ToString(decimals == 0 ? "0" : "0." + new string('0', decimals), CultureInfo.InvariantCulture);

        private static string Opt(double v, int decimals) => v < 0 ? "n/a" : F(v, decimals);

        private static string Unquote(string s) =>
            s != null && s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"' ? s.Substring(1, s.Length - 2).Replace("\"\"", "\"") : s ?? "";

        private static string Csv(string s)
        {
            if (s == null) return "";
            return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
        }
    }
}
