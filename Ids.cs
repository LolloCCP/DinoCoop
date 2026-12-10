using System.Collections.Generic;
using Components;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace DinoCoop
{
    // Stable ids for everything with Health (units, enemies, buildings), assigned in a deterministic order
    // (by spawn position) so both PCs give the same id to the same unit. Entity indices can't be used:
    // local-only entities (camera commands, UI, audio) shift them differently on each PC.
    public static class Ids
    {
        static readonly Dictionary<Entity, int> _e2i = new Dictionary<Entity, int>();
        static readonly Dictionary<int, Entity> _i2e = new Dictionary<int, Entity>();
        static int _next;
        static readonly Dictionary<float3, Entity> _byPos = new Dictionary<float3, Entity>();
        public static int Count => _e2i.Count;
        static EntityQuery _withHealth, _withPos;

        public static void Reset(EntityManager em)
        {
            _e2i.Clear();
            _i2e.Clear();
            _next = 1;
            _order = -1;
            _byPos.Clear();
            if (_withHealth == default)
            {
                _withHealth = em.CreateEntityQuery(ComponentType.ReadOnly<Translation>(), ComponentType.ReadOnly<Health>());
                _withPos = em.CreateEntityQuery(ComponentType.ReadOnly<Translation>());
            }
            Update(em, 1);
        }

        static readonly List<int> _fresh = new List<int>();
        static int _order = -1;

        public static void Update(EntityManager em, int tick)
        {
            if (tick % 64 == 0) Prune(em);
            // no entity added to or moved between the queried chunks since last time: nothing new to number
            int order = _withHealth.GetCombinedComponentOrderVersion();
            if (order == _order) return;
            _order = order;
            using (var ents = _withHealth.ToEntityArray(Allocator.Temp))
            using (var pos = _withHealth.ToComponentDataArray<Translation>(Allocator.Temp))
            {
                var fresh = _fresh;
                fresh.Clear();
                for (int i = 0; i < ents.Length; i++)
                    if (!_e2i.ContainsKey(ents[i])) fresh.Add(i);
                if (fresh.Count > 0)
                {
                    var p = pos; var e = ents;
                    // shortcut: two units spawned on the exact same spot in the same tick fall back to Entity.Index; usually equal on both PCs, the desync check catches it if not
                    fresh.Sort((a, b) =>
                    {
                        int c = p[a].Value.x.CompareTo(p[b].Value.x);
                        if (c == 0) c = p[a].Value.z.CompareTo(p[b].Value.z);
                        if (c == 0) c = p[a].Value.y.CompareTo(p[b].Value.y);
                        return c != 0 ? c : e[a].Index.CompareTo(e[b].Index);
                    });
                    foreach (int i in fresh)
                    {
                        _e2i[ents[i]] = _next;
                        _i2e[_next] = ents[i];
                        _next++;
                    }
                }
            }
        }

        static void Prune(EntityManager em)
        {
            var dead = new List<Entity>();
            foreach (var kv in _e2i)
                if (!em.Exists(kv.Key)) dead.Add(kv.Key);
            foreach (var d in dead)
            {
                _i2e.Remove(_e2i[d]);
                _e2i.Remove(d);
            }
        }

        public static Target ToTarget(EntityManager em, Entity e)
        {
            if (e == Entity.Null || !em.Exists(e)) return default;
            if (_e2i.TryGetValue(e, out int id)) return new Target { Kind = 1, Id = id };
            if (em.HasComponent<Translation>(e)) return new Target { Kind = 2, Pos = em.GetComponentData<Translation>(e).Value };
            return default;
        }

        public static Entity Resolve(EntityManager em, Target t)
        {
            if (t.Kind == 1)
                return _i2e.TryGetValue(t.Id, out var e) && em.Exists(e) ? e : Entity.Null;
            if (t.Kind == 2)
            {
                // static things (trees, stone, ore) never move, so their exact position identifies them;
                // the cursor rests on the same one for many ticks, so remember it instead of scanning the map
                if (_byPos.TryGetValue(t.Pos, out var hit) && em.Exists(hit) && em.HasComponent<Translation>(hit) &&
                    em.GetComponentData<Translation>(hit).Value.Equals(t.Pos)) return hit;
                using (var ents = _withPos.ToEntityArray(Allocator.Temp))
                using (var pos = _withPos.ToComponentDataArray<Translation>(Allocator.Temp))
                    for (int i = 0; i < ents.Length; i++)
                        if (pos[i].Value.Equals(t.Pos))
                        {
                            if (_byPos.Count > 4096) _byPos.Clear();
                            return _byPos[t.Pos] = ents[i];
                        }
            }
            return Entity.Null;
        }

        // Order-independent hash of every unit's id, position and health.
        public static ulong Hash(EntityManager em)
        {
            ulong h = 0;
            using (var ents = _withHealth.ToEntityArray(Allocator.Temp))
            using (var pos = _withHealth.ToComponentDataArray<Translation>(Allocator.Temp))
            using (var hp = _withHealth.ToComponentDataArray<Health>(Allocator.Temp))
            {
                for (int i = 0; i < ents.Length; i++)
                {
                    _e2i.TryGetValue(ents[i], out int id);
                    var v = pos[i].Value;
                    ulong x = Mix((ulong)(uint)id);
                    x = Mix(x ^ math.asuint(v.x));
                    x = Mix(x ^ math.asuint(v.y));
                    x = Mix(x ^ math.asuint(v.z));
                    x = Mix(x ^ math.asuint(hp[i].currentHealth));
                    h += x;
                }
                return Mix(h ^ (ulong)ents.Length);
            }
        }

        static ulong Mix(ulong z)
        {
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}
