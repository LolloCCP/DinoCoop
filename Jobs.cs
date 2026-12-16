using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;

namespace DinoCoop
{
    // The game fills hundreds of containers from parallel jobs, in an order that depends on thread timing and core
    // count. While the simulation runs, such jobs run right away on the main thread, always in the same order. Jobs that
    // can only write to the units they were handed give the same result on any number of threads and stay parallel, and
    // so does everything outside the simulation (rendering, animation, sound).
    static unsafe class Jobs
    {
        public static bool Serial;
        public static int Inline, Parallel; // self-test statistics

        sealed class Info
        {
            public string Name;
            public bool OrderFree;
            public int[] Deferred; // where the job keeps arrays that Unity fills in just before a deferred job starts
        }

        static readonly Dictionary<IntPtr, Info> _jobs = new Dictionary<IntPtr, Info>();
        public static string Summary => $"{_jobs.Count} job kinds, {_jobs.Values.Count(j => j.OrderFree)} can stay parallel";

        public static void Register(IntPtr reflection, Type job)
        {
            if (reflection == IntPtr.Zero || job == null) return;
            var deferred = new List<int>();
            if (typeof(IJobParallelForDefer).IsAssignableFrom(job)) FindArrays(job, 0, deferred); // the only kind that has them
            _jobs[reflection] = new Info { Name = job.FullName, OrderFree = OrderFree(job), Deferred = deferred.ToArray() };
        }

        static FieldInfo[] Fields(Type t) => t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        static void FindArrays(Type t, int at, List<int> into)
        {
            foreach (var f in Fields(t))
            {
                var ft = f.FieldType;
                if (!ft.IsValueType || ft.IsPrimitive || ft.IsEnum || ft.IsPointer) continue;
                int offset = at + UnsafeUtility.GetFieldOffset(f);
                if (ft.IsGenericType && ft.GetGenericTypeDefinition() == typeof(NativeArray<>)) into.Add(offset);
                else if (ft != t) FindArrays(ft, offset, into);
            }
        }

        // Writes nothing but components of the chunk it is working on, and reads none of those from other units.
        static bool OrderFree(Type job)
        {
            bool engine = job.Namespace == "Unity.Transforms" || job.Namespace == "Unity.Rendering"; // a child's matrix only depends on its parent's
            var read = new HashSet<Type>();
            var written = new HashSet<Type>();
            foreach (var f in Fields(job))
            {
                if (HasThreadIndex(f)) return false;
                var t = f.FieldType;
                bool readOnly = f.IsDefined(typeof(ReadOnlyAttribute), true);
                var generic = t.IsGenericType ? t.GetGenericTypeDefinition() : null;
                if (generic == typeof(ComponentTypeHandle<>)) (readOnly ? read : written).Add(t.GetGenericArguments()[0]);
                else if (generic == typeof(ComponentDataFromEntity<>) || generic == typeof(BufferFromEntity<>))
                {
                    if (!readOnly && !engine) return false;
                    if (readOnly) read.Add(t.GetGenericArguments()[0]);
                }
                else if (!readOnly && !engine && !Plain(t)) return false; // a container, a buffer or something with a pointer in it
            }
            return !written.Overlaps(read);
        }

        static bool Plain(Type t)
        {
            if (t.IsPointer || !t.IsValueType) return false;
            if (t.IsPrimitive) return t != typeof(IntPtr) && t != typeof(UIntPtr);
            if (t.IsEnum || t == typeof(EntityTypeHandle)) return true;
            return !t.IsDefined(typeof(NativeContainerAttribute), false) && Fields(t).All(f => f.FieldType != t && Plain(f.FieldType));
        }

        static bool HasThreadIndex(FieldInfo f)
        {
            if (f.IsDefined(typeof(NativeSetThreadIndexAttribute), true)) return true;
            var t = f.FieldType;
            return t.IsValueType && !t.IsPrimitive && !t.IsEnum && t != f.DeclaringType && Fields(t).Any(HasThreadIndex);
        }

        // true: the job stays parallel. Otherwise everything it waits for is done and it is set to run on the spot.
        static bool StaysParallel(ref JobsUtility.JobScheduleParameters p, bool parallel)
        {
            if (!Serial || p.ScheduleMode == (int)ScheduleMode.Run) return true;
            if (parallel && _jobs.TryGetValue(p.ReflectionData, out var info) && info.OrderFree) { Parallel++; return true; }
            Inline++;
            p.Dependency.Complete();
            p.Dependency = default;
            p.ScheduleMode = (int)ScheduleMode.Run;
            return false;
        }

        [HarmonyPatch(typeof(JobsUtility))]
        static class SchedulePatch
        {
            [HarmonyPrefix, HarmonyPatch(nameof(JobsUtility.Schedule))]
            static void Single(ref JobsUtility.JobScheduleParameters parameters) => StaysParallel(ref parameters, false);

            [HarmonyPrefix, HarmonyPatch(nameof(JobsUtility.ScheduleParallelFor))]
            static void For(ref JobsUtility.JobScheduleParameters parameters) => StaysParallel(ref parameters, true); // in the same batches: some jobs count on their size

            // The length is only known once the jobs before it are done: they are, so do what Unity does at that point.
            [HarmonyPrefix, HarmonyPatch(nameof(JobsUtility.ScheduleParallelForDeferArraySize))]
            static bool Deferred(ref JobsUtility.JobScheduleParameters parameters, int innerloopBatchCount, void* listData, ref JobHandle __result)
            {
                if (StaysParallel(ref parameters, true)) return true;
                if (_jobs.TryGetValue(parameters.ReflectionData, out var info))
                    foreach (int offset in info.Deferred)
                    {
                        byte* array = (byte*)parameters.JobDataPtr + offset; // NativeArray: pointer, length, ...
                        long list = *(long*)array;
                        if ((list & 1) == 0) continue; // a normal array
                        *(long*)array = *(long*)(list - 1);
                        *(int*)(array + 8) = *(int*)(list - 1 + 8);
                    }
                __result = JobsUtility.ScheduleParallelFor(ref parameters, *(int*)((byte*)listData + 8), innerloopBatchCount);
                return false;
            }
        }

        // Every kind of job is announced here once, before its first use.
        [HarmonyPatch]
        static class AnnouncePatch
        {
            static IEnumerable<MethodBase> TargetMethods() => typeof(JobsUtility).GetMethods(AccessTools.all)
                .Where(m => m.Name == "CreateJobReflectionData" && m.GetMethodBody() != null && !m.GetParameters().Any(p => p.ParameterType.Name == "JobType"));

            static void Postfix(IntPtr __result, object[] __args) => Register(__result, (Type)(__args[1] as Type ?? __args[0]));
        }

        public static IEnumerable<string> OrderFreeNames => _jobs.Values.Where(j => j.OrderFree).Select(j => j.Name).OrderBy(n => n);
    }
}
