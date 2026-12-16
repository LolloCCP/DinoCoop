using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Components;
using Components.RawComponents.ResearchComponents;
using HarmonyLib;
using Systems;
using Unity.Entities;
using Unity.Mathematics;

namespace DinoCoop
{
    // Removes the per-PC state the game's simulation depends on, so the same inputs give the same game.
    static unsafe class Determinism
    {
        static EntityQuery _random;
        static int _archetypes, _queries;

        // Before every simulated frame (and every frame while the shared save loads).
        public static void BeginFrame(EntityManager em)
        {
            em.CompleteAllJobs(); // nothing may still read the random state
            OrderArchetypes(em);
            if (Session.Active) RecycleNumbers(em);
        }

        static uint _seeded;
        public static ulong UsedThreads;
        static readonly Dictionary<System.Type, (uint salt, bool rendering)> _kinds = new Dictionary<System.Type, (uint, bool)>();

        public static void BeginSystem(SystemBase system)
        {
            var em = system.EntityManager;
            OrderArchetypes(em);
            UseShared(em, Simulates(system.CheckedState()->m_SystemID));
            var type = system.GetType();
            if (!_kinds.TryGetValue(type, out var kind))
            {
                kind = (2166136261u, type.Namespace == "Unity.Rendering");
                foreach (char c in type.FullName) kind.salt = (kind.salt ^ c) * 16777619u;
                _kinds[type] = kind;
            }
            Jobs.Serial = !kind.rendering;
            Session.Reseed(kind.salt);
            if (!kind.rendering) SeedThreadRandom(em, Session.FrameSeed(kind.salt));
        }

        // The game seeds these once, from the clock, when the process starts: attack targets, training, workers
        // and more roll different numbers on each PC.
        static void SeedThreadRandom(EntityManager em, uint seed)
        {
            if (_random == default) _random = em.CreateEntityQuery(ComponentType.ReadOnly<ThreadRandomSingleton>());
            if (_random.IsEmptyIgnoreFilter) return;
            var buffer = _random.GetSingleton<ThreadRandomSingleton>().Random.buffer;
            // One stream per thread, and which thread number runs the jobs differs per PC: the same stream for all of them.
            if (SelfTest.Enabled) for (int i = 0; i < 128; i++) if (buffer[i].Random.state != _seeded && _seeded != 0) UsedThreads |= i < 64 ? 1UL << i : 0;
            var r = Random.CreateFromIndex(seed >> 1);
            _seeded = r.state;
            for (int i = 0; i < 128; i++) buffer[i].Random = r;
        }

        // Systems visit units archetype by archetype, in the order this PC first created each archetype. A host who was
        // already playing has another order than a partner coming from the menu: use the same fixed order on both.
        public static void OrderArchetypes(EntityManager em)
        {
            var access = em.GetCheckedEntityDataAccess();
            ref var archetypes = ref access->EntityComponentStore->m_Archetypes;
            ref var queries = ref access->EntityQueryManager->m_EntityGroupDatas;
            if (archetypes.Length == _archetypes && queries.Length == _queries) return;
            em.CompleteAllJobs(); // scheduled jobs hold on to these lists
            // Unity's StableHash depends on which types this process met first; nothing but its profiler uses the field,
            // so replace it with a key that only depends on the set of components (new archetypes are at the end).
            for (int i = _archetypes; i < archetypes.Length; i++)
            {
                var arch = archetypes.Ptr[i];
                ulong key = 0;
                for (int t = 0; t < arch->TypesCount; t++)
                {
                    ulong h = TypeManager.GetTypeInfo(arch->Types[t].TypeIndex).StableTypeHash + (arch->Types[t].IsChunkComponent ? 0x9E3779B97F4A7C15UL : 0);
                    h = (h ^ (h >> 32)) * 0xD6E8FEB86659FD93UL;
                    key += h ^ (h >> 32);
                }
                arch->StableHash = key;
            }
            _archetypes = archetypes.Length;
            _queries = queries.Length;

            // insertion sorts: the lists stay sorted, only the few new entries at the end move
            var a = archetypes.Ptr; // queries created later copy this order
            for (int i = 1; i < archetypes.Length; i++)
            {
                var x = a[i];
                int j = i - 1;
                for (; j >= 0 && a[j]->StableHash > x->StableHash; j--) a[j + 1] = a[j];
                a[j + 1] = x;
            }
            for (int q = 0; q < queries.Length; q++)
            {
                var data = queries.Ptr[q];
                var m = data->MatchingArchetypes.Ptr;
                bool moved = false;
                for (int i = 1; i < data->MatchingArchetypes.Length; i++)
                {
                    var x = m[i];
                    int j = i - 1;
                    for (; j >= 0 && m[j]->Archetype->StableHash > x->Archetype->StableHash; j--) { m[j + 1] = m[j]; moved = true; }
                    m[j + 1] = x;
                }
                if (moved) data->MatchingChunkCache.InvalidateCache();
            }
        }

        // Entity numbers decide the order of hash maps and some random rolls, and Unity recycles old numbers, so they
        // depend on everything this PC did before. From here on hand out the same untouched numbers on both PCs.
        // shortcut: a save building more than 131072 entities, or a host with that many left over, loses this guarantee (logged).
        public const int LoadNumbers = 1 << 17, GameNumbers = 1 << 18, LastNumber = (1 << 20) - 1;

        public static void NumberEntitiesFrom(EntityManager em, int first, uint seed)
        {
            em.CompleteAllJobs();
            var store = em.GetCheckedEntityDataAccess()->EntityComponentStore;
            store->EnsureCapacity(LastNumber + 1);
            int last = -1, used = 0, version = (int)(seed >> 2) + 1;
            for (int i = store->EntitiesCapacity - 1; i >= first; i--)
            {
                if (store->m_EntityInChunkByEntity[i].Chunk != null) { used++; continue; }
                store->m_EntityInChunkByEntity[i].IndexInChunk = last;
                store->m_VersionByEntity[i] = version;
                last = i;
            }
            store->m_NextFreeEntityIndex = last;
            store->m_EntityCreateDestroyVersion++;
            if (used > 0) Plugin.Log.LogInfo($"{used} entities already numbered above {first}"); // after an earlier co-op game: drawing data and menu settings
        }

        // While playing, panels, camera and drawing create entities too, and differently on each PC. They take numbers below
        // GameNumbers; the simulation takes them above, always fresh ones, so both PCs number its units the same.
        static readonly int[] _unused = new int[LastNumber - GameNumbers]; // versions of the untouched numbers
        static readonly Dictionary<int, bool> _simulates = new Dictionary<int, bool>();
        static int _localHead;
        static bool _shared;
        public static bool Shared => _shared;
        public static int NextShared { get; private set; }

        public static void SplitNumbers(EntityManager em, uint seed)
        {
            NumberEntitiesFrom(em, GameNumbers, seed);
            _shared = false;
            _simulates.Clear();
            foreach (var s in em.World.Systems)
                _simulates[s.CheckedState()->m_SystemID] = s.GetType().Assembly == typeof(MoveSystem).Assembly && !(s is CameraControllerSystem) && !(s is GameCursorSystem) && !(s is SaveLoadSystem) && s.GetType().Name != "MinimapSystem" && s.GetType().Name != "AudioBridge" && s.GetType().Name != "AdviceTriggerSystem" &&
                    s.GetType().Namespace != "Systems.DrawSystems" && s.GetType().Namespace != "Systems.InputSystems" &&
                    s.GetType().Namespace != "Systems.GameStateSystems" && s.GetType().Namespace != "Systems.IndicatorsSystems";
            CollectShared(em);
            // a few numbers of an earlier co-op game are still taken, maybe on one PC only: start somewhere else each time
            NextShared = GameNumbers + (int)(seed & 63) * 4096;
            while (em.GetCheckedEntityDataAccess()->EntityComponentStore->m_EntityInChunkByEntity[NextShared].Chunk != null) NextShared++;
            CollectLocal(em);
        }

        static void CollectShared(EntityManager em)
        {
            var store = em.GetCheckedEntityDataAccess()->EntityComponentStore;
            NextShared = Chain(store, GameNumbers, LastNumber);
            for (int i = 0; i < _unused.Length; i++) _unused[i] = store->m_VersionByEntity[GameNumbers + i];
        }

        static void CollectLocal(EntityManager em)
        {
            var store = em.GetCheckedEntityDataAccess()->EntityComponentStore;
            store->m_NextFreeEntityIndex = Chain(store, 0, GameNumbers);
        }

        // Links the free numbers in [from, to) in ascending order. Unity only grows its tables at the very last number.
        static int Chain(EntityComponentStore* store, int from, int to)
        {
            int next = LastNumber;
            for (int i = to - 1; i >= from; i--)
                if (store->m_EntityInChunkByEntity[i].Chunk == null) { store->m_EntityInChunkByEntity[i].IndexInChunk = next; next = i; }
            return next;
        }

        // A system that creates something for one PC's interface only would shift every later number: jump both PCs ahead
        // to the same number. Both see the same two values on the same tick.
        public static void AlignNumbers(int a, int b)
        {
            int to = System.Math.Max(a, b) + 4096;
            if (a == b || to <= NextShared || to > LastNumber - (1 << 15)) return;
            Plugin.Log.LogInfo($"Tick {Session.Tick}: entity numbers {a} / {b}, continuing from {to}");
            NextShared = to;
            UseShared(Session.World.EntityManager, true); // skips the ones in use
            UseShared(Session.World.EntityManager, false);
        }

        // Used numbers are not recycled right away; collect them now and then, on the same tick on both PCs.
        static void RecycleNumbers(EntityManager em)
        {
            if (NextShared > LastNumber - (1 << 16)) CollectShared(em);
            if (Session.Tick % 1800 == 0) CollectLocal(em);
        }

        // Self-test: who took the shared numbers, and for what.
        static void LogTaken(EntityComponentStore* store, int from, int to)
        {
            string who = "?";
            foreach (var s in Session.World.Systems) if (s.CheckedState()->m_SystemID == _user) who = s.GetType().Name;
            SelfTest.Numbers.Append(Session.Tick).Append(' ').Append(who).Append(' ').Append(to - from);
            for (int i = from; i < to && i < from + 6; i++)
            {
                SelfTest.Numbers.Append(" [");
                if (store->m_EntityInChunkByEntity[i].Chunk != null)
                    for (int t = 1; t < store->m_ArchetypeByEntity[i]->TypesCount && t < 6; t++) SelfTest.Numbers.Append(TypeManager.GetTypeInfo(store->m_ArchetypeByEntity[i]->Types[t].TypeIndex).Type?.Name).Append(',');
                SelfTest.Numbers.Append(']');
            }
            SelfTest.Numbers.Append('\n');
        }

        static int _user;
        static ulong _order;

        // Self-test: which systems change the order units are visited in.
        public static void LogOrder(EntityManager em, string who)
        {
            ulong order = 1;
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.Transforms.Translation>(), ComponentType.ReadOnly<Health>()))
            using (var es = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in es) order = (order ^ (uint)e.Index) * 1099511628211UL;
            if (order == _order) return;
            _order = order;
            SelfTest.Numbers.Append(Session.Tick).Append(" ORDER ").Append(who).Append(' ').Append(order.ToString("X16")).Append('\n');
        }

        static readonly HashSet<int> _stray = new HashSet<int>();

        // Self-test: placed objects that got one of the numbers meant for this PC's own entities.
        public static void LogStrays(EntityManager em)
        {
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.Transforms.Translation>(), ComponentType.ReadOnly<Components.RawComponents.ObjectId>()))
            using (var es = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in es)
                    if (e.Index < LoadNumbers && _stray.Add(e.Index))
                    {
                        var arch = em.GetCheckedEntityDataAccess()->EntityComponentStore->m_ArchetypeByEntity[e.Index];
                        SelfTest.Numbers.Append(Session.Tick).Append(" STRAY ").Append(em.HasComponent<Health>(e)).Append(' ');
                        for (int t = 1; t < arch->TypesCount && t < 25; t++) SelfTest.Numbers.Append(TypeManager.GetTypeInfo(arch->Types[t].TypeIndex).Type?.Name).Append(',');
                        SelfTest.Numbers.Append('\n');
                    }
        }

        public static bool Simulates(int systemId) => _simulates.TryGetValue(_user = systemId, out bool yes) && yes;

        // Returns the previous choice.
        public static bool UseShared(EntityManager em, bool shared)
        {
            bool before = _shared;
            if (shared == before || !Session.Active) return before;
            var store = em.GetCheckedEntityDataAccess()->EntityComponentStore;
            if (shared)
            {
                _localHead = store->m_NextFreeEntityIndex;
                store->m_NextFreeEntityIndex = NextShared;
            }
            else
            {
                int n = NextShared;
                while (n < LastNumber && (store->m_EntityInChunkByEntity[n].Chunk != null || store->m_VersionByEntity[n] != _unused[n - GameNumbers])) n++;
                if (SelfTest.Numbers != null && n != NextShared) LogTaken(store, NextShared, n);
                NextShared = n;
                store->m_NextFreeEntityIndex = _localHead;
            }
            _shared = shared;
            return before;
        }

        // Which chunk an entity with a mesh or group lands in is decided by a hash table per archetype, over the numbers
        // of its shared values. Both keep their history after a game is unloaded: clear it.
        public static void ForgetChunkHistory(EntityManager em)
        {
            var access = em.GetCheckedEntityDataAccess();
            ref var archetypes = ref access->EntityComponentStore->m_Archetypes;
            for (int i = 0; i < archetypes.Length; i++)
            {
                var arch = archetypes.Ptr[i];
                if (arch->EntityCount > 0 || arch->NumSharedComponents == 0) continue;
                arch->FreeChunksBySharedComponents.Dispose();
                arch->FreeChunksBySharedComponents.Init(16);
            }
            var shared = access->ManagedComponentStore;
            int next = -1;
            for (int i = shared.m_SharedComponentData.Count - 1; i > 0; i--)
                if (shared.m_SharedComponentData[i] == null) { shared.m_SharedComponentInfo.Ptr[i].Version = next; next = i; }
            shared.m_FreeListIndex = next;
        }

        static readonly Dictionary<System.Type, bool[]> _padding = new Dictionary<System.Type, bool[]>();

        // true for the bytes no field covers: they keep whatever was in memory before
        static bool[] Padding(System.Type type, int size)
        {
            if (!_padding.TryGetValue(type, out var pad))
            {
                pad = new bool[size];
                for (int i = 0; i < size; i++) pad[i] = true;
                Cover(type, 0, pad);
                _padding[type] = pad;
            }
            return (bool[])pad.Clone(); // the caller also blanks entity references
        }

        static void Cover(System.Type type, int at, bool[] pad)
        {
            var fields = type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (type.IsPrimitive || type.IsEnum || type.IsPointer || fields.Length == 0 || type.Name.Contains("e__FixedBuffer"))
            {
                int n = type.IsPointer ? 8 : Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf(type.IsEnum ? System.Enum.GetUnderlyingType(type) : type);
                for (int i = at; i < at + n && i < pad.Length; i++) pad[i] = false;
                return;
            }
            foreach (var f in fields) Cover(f.FieldType, at + Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(f), pad);
        }

        // Self-test: which components every entity has, by entity number.
        public static void Composition(EntityManager em, string label, StringBuilder sb)
        {
            ref var archetypes = ref em.GetCheckedEntityDataAccess()->EntityComponentStore->m_Archetypes;
            for (int a = 0; a < archetypes.Length; a++)
            {
                var arch = archetypes.Ptr[a];
                if (arch->EntityCount == 0) continue;
                var names = new List<string>();
                for (int t = 1; t < arch->TypesCount; t++) names.Add(TypeManager.GetTypeInfo(arch->Types[t].TypeIndex).DebugTypeName + (arch->Types[t].IsChunkComponent ? "(chunk)" : ""));
                names.Sort(System.StringComparer.Ordinal);
                sb.Append(label).Append('|').Append(arch->StableHash.ToString("X16")).Append('|').Append(string.Join(",", names)).Append('|');
                for (int c = 0; c < arch->Chunks.Count; c++)
                    for (int e = 0; e < arch->Chunks[c]->Count; e++) sb.Append(((Entity*)&arch->Chunks[c]->Buffer)[e].Index).Append(' ');
                sb.Append('\n');
            }
        }

        // Self-test: the chunks a query walks, in order: archetype, entity count, first entity number.
        public static string Chunks(EntityManager em, params ComponentType[] types)
        {
            var sb = new StringBuilder();
            using (var q = em.CreateEntityQuery(types))
            using (var chunks = q.CreateArchetypeChunkArray(Unity.Collections.Allocator.Temp))
                foreach (var c in chunks)
                    sb.Append(c.m_Chunk->Archetype->StableHash.ToString("X16").Substring(0, 6)).Append(':').Append(c.Count).Append(':').Append(((Entity*)&c.m_Chunk->Buffer)->Index).Append(' ');
            return sb.ToString();
        }

        // Self-test: one order-independent hash per component type over the whole world, to see what diverges first.
        // Entity and blob references are skipped: they are local numbers and addresses.
        public static void Dump(EntityManager em, int tick, StringBuilder into, HashSet<string> rowTypes, StringBuilder rows)
        {
            var sums = new SortedDictionary<string, (ulong hash, int count)>(System.StringComparer.Ordinal);
            ref var archetypes = ref em.GetCheckedEntityDataAccess()->EntityComponentStore->m_Archetypes;
            for (int a = 0; a < archetypes.Length; a++)
            {
                var arch = archetypes.Ptr[a];
                if (arch->EntityCount == 0 || arch->Prefab && tick > 1) continue; // prefabs: only as the game starts
                for (int t = 1; t < arch->FirstBufferComponent; t++)
                {
                    int type = arch->Types[t].TypeIndex, size = arch->SizeOfs[t];
                    ref readonly var info = ref TypeManager.GetTypeInfo(type);
                    var skip = Padding(info.Type, size);
                    var eo = TypeManager.GetEntityOffsets(in info);
                    for (int i = 0; i < info.EntityOffsetCount; i++) for (int b = 0; b < 8; b++) skip[eo[i].Offset + b] = true;
                    var bo = TypeManager.GetBlobAssetRefOffsets(in info);
                    for (int i = 0; i < info.BlobAssetRefOffsetCount; i++) for (int b = 0; b < 8; b++) skip[bo[i].Offset + b] = true;
                    ulong sum = 0;
                    bool listed = rowTypes.Contains(info.Type.Name);
                    int at = -1; // Translation, to recognise the same entity in another run
                    for (int k = 1; listed && k < arch->FirstBufferComponent; k++)
                        if (arch->Types[k].TypeIndex == TypeManager.GetTypeIndex<Unity.Transforms.Translation>()) at = arch->Offsets[k];
                    for (int c = 0; c < arch->Chunks.Count; c++)
                    {
                        var chunk = arch->Chunks[c];
                        byte* p = (byte*)&chunk->Buffer + arch->Offsets[t];
                        for (int e = 0; e < chunk->Count; e++, p += size)
                        {
                            ulong h = 14695981039346656037UL;
                            for (int b = 0; b < size; b++) if (!skip[b]) h = (h ^ p[b]) * 1099511628211UL;
                            sum += h ^ (h >> 29);
                            if (!listed) continue;
                            rows.Append(tick).Append(' ').Append(info.Type.Name).Append(' ');
                            if (at >= 0) rows.Append(((float3*)((byte*)&chunk->Buffer + at))[e].ToString().Replace(" ", ""));
                            for (int b = 0; b < size; b++) { if (b % 4 == 0) rows.Append(' '); rows.Append(skip[b] ? "--" : p[b].ToString("X2")); }
                            rows.Append('\n');
                        }
                    }
                    string name = (arch->Prefab ? "prefab:" : "") + info.DebugTypeName;
                    sums.TryGetValue(name, out var old);
                    sums[name] = (old.hash + sum, old.count + arch->EntityCount);
                }
            }
            for (int a = 0; a < archetypes.Length; a++) // tags, buffers, managed and shared components: only how many
            {
                var arch = archetypes.Ptr[a];
                if (arch->Prefab || arch->EntityCount == 0) continue;
                for (int t = arch->FirstBufferComponent; t < arch->TypesCount; t++)
                {
                    string name = "#" + TypeManager.GetTypeInfo(arch->Types[t].TypeIndex).DebugTypeName + (arch->Types[t].IsChunkComponent ? "(chunk)" : "");
                    sums.TryGetValue(name, out var old);
                    sums[name] = (0, old.count + arch->EntityCount);
                }
            }
            // the order systems visit units in, and the raw entity numbers
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<Unity.Transforms.Translation>(), ComponentType.ReadOnly<Health>()))
            using (var ents = q.ToEntityArray(Unity.Collections.Allocator.Temp))
            using (var pos = q.ToComponentDataArray<Unity.Transforms.Translation>(Unity.Collections.Allocator.Temp))
            {
                ulong order = 1, index = 1;
                for (int i = 0; i < ents.Length; i++)
                {
                    order = (order ^ math.hash(pos[i].Value)) * 1099511628211UL;
                    index = (index ^ (uint)ents[i].Index) * 1099511628211UL;
                }
                sums["=visit-order"] = (order, ents.Length);
                sums["=entity-numbers"] = (index, ents.Length);
            }
            foreach (var kv in sums) into.Append(tick).Append(' ').Append(kv.Key).Append(' ').Append(kv.Value.count).Append(' ').Append(kv.Value.hash.ToString("X16")).Append('\n');
        }
    }

    // Systems keep timers and flags from one game to the next (and the game never clears them), so a host who was
    // already playing starts with other values than a partner coming from the menu. Remember them as they are when
    // the program starts and put them back whenever a shared save begins to load.
    [HarmonyPatch(typeof(GameWorldLoaderSystem), "OnStartRunning")]
    static class SystemStatePatch
    {
        static readonly List<(ComponentSystemBase system, FieldInfo field, object value)> _fresh = new List<(ComponentSystemBase, FieldInfo, object)>();

        static bool Local(System.Type t) =>
            t == typeof(GameWorldLoaderSystem) || t == typeof(SaveLoadSystem) || t == typeof(CameraControllerSystem) || t == typeof(GameCursorSystem) ||
            t.Namespace == "Systems.DrawSystems" || t.Namespace == "Systems.InputSystems";

        static bool Plain(System.Type t) => t.IsPrimitive && t != typeof(System.IntPtr) && t != typeof(System.UIntPtr) || t.IsEnum || t.Namespace == "Unity.Mathematics";

        // In the main menu, before the first game of this process.
        public static void Capture(World world)
        {
            if (_fresh.Count > 0) return;
            foreach (var s in world.Systems)
                for (var t = s.GetType(); t != null && t.Assembly == typeof(Systems.MoveSystem).Assembly; t = t.BaseType)
                {
                    if (Local(t)) break;
                    foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (!f.IsInitOnly && Plain(f.FieldType)) _fresh.Add((s, f, f.GetValue(s)));
                }
            Plugin.Log.LogInfo($"Remembered {_fresh.Count} system values");
        }

        static void Postfix()
        {
            if (!Session.Armed) return;
            // Researches of the previous game stay attached to the prefabs, and everything built from them inherits that.
            var em = Session.World.EntityManager;
            using (var q = em.CreateEntityQuery(typeof(EnemyLoiteringData), typeof(Prefab)))
            using (var es = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in es) em.SetComponentData(e, new EnemyLoiteringData(default, 10f)); // rolled when this process started
            using (var q = em.CreateEntityQuery(typeof(AnimalTarget), typeof(Prefab)))
            using (var es = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in es) em.SetComponentData(e, new AnimalTarget { idleTimeCooldown = 9f });
            foreach (var type in new ComponentType[] { typeof(ResearchAffectedData), typeof(ResearchObjectLock), typeof(ResearchObjectLockId) })
                using (var q = em.CreateEntityQuery(type, typeof(Prefab))) em.RemoveComponent(q, type);
            Session.Loading = true;
            FogArrivalPatch.Reset();
            View.Reset(Session.World);
            Determinism.NumberEntitiesFrom(Session.World.EntityManager, Determinism.LoadNumbers, Session.Seed);
            Determinism.ForgetChunkHistory(em);
            int changed = 0;
            foreach (var (system, field, value) in _fresh)
                if (system.World != null && !value.Equals(field.GetValue(system))) { field.SetValue(system, value); changed++; }
            Plugin.Log.LogInfo($"Reset {changed} system values");
        }
    }

    // New archetypes appear while systems run, and the same system may walk them right away: sort as they are registered.
    // The native (Burst) code behind command buffers registers them out of sight, so also after a playback and
    // before every system.
    [HarmonyPatch]
    static class ArchetypeOrderPatch
    {
        static IEnumerable<MethodBase> TargetMethods() => new MethodBase[]
        {
            AccessTools.Method(typeof(EntityQueryManager), nameof(EntityQueryManager.AddAdditionalArchetypes)),
            AccessTools.Method(typeof(EntityCommandBuffer), nameof(EntityCommandBuffer.Playback), new[] { typeof(EntityManager) }),
        };

        static void Postfix()
        {
            if (Session.Active || Session.Armed) Determinism.OrderArchetypes(Session.World.EntityManager);
        }
    }

    // To add or remove a component on many units at once Unity sorts them by the memory address of their chunk, which is
    // different on every PC: sort by archetype and chunk number, the order everything else visits them in.
    [HarmonyPatch(typeof(EntityComponentStore), "SortEntityInChunk")]
    static unsafe class BulkChangeOrderPatch
    {
        struct Key : System.IComparable<Key>
        {
            public ulong Archetype, Place;
            public int CompareTo(Key o) => Archetype != o.Archetype ? Archetype.CompareTo(o.Archetype) : Place.CompareTo(o.Place);
        }

        static bool Prefix(EntityInChunk* entityInChunks, int count)
        {
            if (!Session.Active && !Session.Armed) return true;
            Determinism.OrderArchetypes(Session.World.EntityManager); // every archetype has its fixed key
            var keys = new Key[count];
            var items = new EntityInChunk[count];
            bool sorted = true;
            for (int i = 0; i < count; i++)
            {
                var e = items[i] = entityInChunks[i];
                if (e.Chunk != null) keys[i] = new Key { Archetype = e.Chunk->Archetype->StableHash, Place = (ulong)(uint)e.Chunk->ListIndex << 32 | (uint)e.IndexInChunk };
                sorted &= i == 0 || keys[i - 1].CompareTo(keys[i]) <= 0;
            }
            if (sorted) return false;
            System.Array.Sort(keys, items);
            for (int i = 0; i < count; i++) entityInChunks[i] = items[i];
            return false;
        }
    }

    // The same from a command buffer happens in native code, out of reach: ask for one unit at a time.
    [HarmonyPatch(typeof(EntityCommandBuffer), nameof(EntityCommandBuffer.RemoveComponentForEntityQuery), new[] { typeof(EntityQuery), typeof(ComponentType) })]
    static class DelayedBulkRemovePatch
    {
        static bool Prefix(ref EntityCommandBuffer __instance, EntityQuery entityQuery, ComponentType componentType)
        {
            if (!Session.Active && !Session.Armed) return true;
            using (var es = entityQuery.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in es) __instance.RemoveComponent(e, componentType);
            return false;
        }
    }

    // The end of the deadly cold does the same from inside a native job: warm everybody up just before it, one at a time.
    [HarmonyPatch]
    static class ColdEndPatch
    {
        static MethodBase TargetMethod() => AccessTools.Method(AccessTools.Inner(typeof(DeadlyColdSystem), "DeadlyColdEndJob"), "Schedule");

        static void Prefix(SystemBase system, EntityQuery coldCitizensQuery, EntityCommandBuffer changeBuffer)
        {
            if (Session.Active && system.GetSingleton<EndDisasterSingleton>().type == ScriptableObjectDefinitions.DisasterType.DeadlyCold)
                changeBuffer.RemoveComponentForEntityQuery(coldCitizensQuery, ComponentType.ReadWrite<Cold>());
        }
    }

    // Delayed creations belong to the system that asked for them.
    [HarmonyPatch(typeof(EntityCommandBuffer), nameof(EntityCommandBuffer.Playback), new[] { typeof(EntityManager) })]
    static class PlaybackNumbersPatch
    {
        static void Prefix(ref EntityCommandBuffer __instance, EntityManager mgr, out bool __state) =>
            __state = Session.Active && mgr.World == Session.World && (__instance.SystemID == 0 ? Determinism.Shared : Determinism.UseShared(mgr, Determinism.Simulates(__instance.SystemID))); // 0: made by the running system itself

        static void Postfix(EntityManager mgr, bool __state)
        {
            if (Session.Active && mgr.World == Session.World) Determinism.UseShared(mgr, __state);
        }
    }

    // Each system starts from the same state whatever this PC's panels, camera or drawing did before it: earlier jobs are
    // finished and its dice are its own.
    [HarmonyPatch(typeof(SystemBase), nameof(SystemBase.Update))]
    static class SystemIsolationPatch
    {
        static void Prefix(SystemBase __instance, out bool __state)
        {
            __state = Jobs.Serial;
            if (!(Session.Active || Session.Armed) || __instance.World != Session.World) return;
            long t = System.Diagnostics.Stopwatch.GetTimestamp();
            Determinism.BeginSystem(__instance);
            SelfTest.Overhead += System.Diagnostics.Stopwatch.GetTimestamp() - t;
        }

        static void Postfix(SystemBase __instance, bool __state)
        {
            Jobs.Serial = __state;
            if ((Session.Active || Session.Armed) && __instance.World == Session.World)
            {
                __instance.EntityManager.CompleteAllJobs();
                Determinism.UseShared(__instance.EntityManager, false);
                if (SelfTest.Numbers != null && Session.Active && !(__instance is Systems.GameStateSystems.GameStateUpdateHandler)) Determinism.LogOrder(__instance.EntityManager, __instance.GetType().Name);
            }
        }
    }

    // The fog of war is computed on the graphics card and arrives whenever that is done, but it decides where one can
    // build and which units can be targeted: let it always arrive the same number of ticks after it was asked for.
    [HarmonyPatch(typeof(FogOfWarCalculationSystem), "DoComputeShaderFogOfWar")]
    static class FogArrivalPatch
    {
        const int Ticks = 4; // enough for the card to finish without us waiting for it
        static int _wait;
        static float _timer;

        public static void Reset() => _wait = 0;

        static bool Prefix(FogOfWarCalculationSystem __instance)
        {
            if (!Session.Active && !Session.Armed) return true;
            if (_wait > 0 && --_wait > 0)
            {
                __instance._fogUpdateTimer -= __instance.Time.DeltaTime;
                return false;
            }
            // runs the callbacks if they did not run yet
            if (!__instance._requestDynamic.done) __instance._requestDynamic.WaitForCompletion();
            if (!__instance._requestStatic.done) __instance._requestStatic.WaitForCompletion();
            _timer = __instance._fogUpdateTimer;
            return true;
        }

        static void Postfix(FogOfWarCalculationSystem __instance, bool __runOriginal)
        {
            if (__runOriginal && __instance._fogUpdateTimer > _timer) _wait = Ticks; // it just asked for the next map
        }
    }

    // Path requests are stamped with this PC's rendered-frame number and looked up by it: use the shared tick.
    [HarmonyPatch(typeof(Navigation), nameof(Navigation.Update))]
    static class NavigationFramePatch
    {
        static void Postfix(ref Navigation __instance)
        {
            if (Session.Active) __instance._frame = Session.Tick + 1;
            else if (Session.Armed) __instance._frame = 0;
        }
    }
}
