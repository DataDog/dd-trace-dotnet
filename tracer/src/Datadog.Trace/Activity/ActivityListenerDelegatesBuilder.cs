// <copyright file="ActivityListenerDelegatesBuilder.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Reflection;
using System.Reflection.Emit;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.SourceGenerators;
using Datadog.Trace.Util;

namespace Datadog.Trace.Activity
{
    internal static class ActivityListenerDelegatesBuilder
    {
        // The started/stopped/ShouldListenTo methods take the handler as their first parameter, so each is
        // emitted (and JIT-compiled) once, then bound to each listener's handler as a closed delegate.
        public static DynamicMethod CreateOnActivityStartedMethod(Type activityType, ActivityShape shape)
        {
            var onActivityStartedMethodInfo = typeof(ActivityListenerHandler).GetMethod(nameof(ActivityListenerHandler.OnActivityStarted), BindingFlags.Static | BindingFlags.Public)!;
            return CreateActivityCallbackMethod("OnActivityStartedDyn", activityType, shape, onActivityStartedMethodInfo);
        }

        public static DynamicMethod CreateOnActivityStoppedMethod(Type activityType, ActivityShape shape)
        {
            var onActivityStoppedMethodName = shape == ActivityShape.Activity6 ? nameof(ActivityListenerHandler.OnActivityStoppedWithStatus) : nameof(ActivityListenerHandler.OnActivityStopped);
            var onActivityStoppedMethodInfo = typeof(ActivityListenerHandler).GetMethod(onActivityStoppedMethodName, BindingFlags.Static | BindingFlags.Public)!;
            return CreateActivityCallbackMethod("OnActivityStoppedDyn", activityType, shape, onActivityStoppedMethodInfo);
        }

        public static DynamicMethod CreateOnShouldListenToMethod(Type activitySourceType, MethodInfo onShouldListenToMethodInfo)
        {
            var dynMethod = new DynamicMethod(
                "OnShouldListenToDyn",
                typeof(bool),
                [typeof(IActivityHandler), activitySourceType],
                typeof(ActivityListener).Module,
                true);

            var proxyResult = DuckType.GetOrCreateProxyType(typeof(IActivitySource), activitySourceType);
            var proxyType = proxyResult.ProxyType;
            if (proxyType is null)
            {
                ThrowHelper.ThrowNullReferenceException($"Resulting proxy type after ducktyping {activitySourceType} is null");
            }

            var method = onShouldListenToMethodInfo.MakeGenericMethod(proxyType);
            var proxyTypeCtor = proxyType.GetConstructors()[0];

            var il = dynMethod.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Newobj, proxyTypeCtor);
            il.EmitCall(OpCodes.Call, method, null);
            il.Emit(OpCodes.Ret);

            return dynMethod;
        }

        public static Delegate BindActivityCallback(DynamicMethod method, Type activityType, IActivityHandler handler)
            => method.CreateDelegate(typeof(Action<>).MakeGenericType(activityType), handler);

        public static Delegate BindShouldListenTo(DynamicMethod method, Type activitySourceType, IActivityHandler handler)
            => method.CreateDelegate(typeof(Func<,>).MakeGenericType(activitySourceType, typeof(bool)), handler);

        public static Delegate CreateOnSampleDelegate(Type activitySamplingResultType, Type activityCreationOptionsType, Type activityContextType, Type sampleActivityType, MethodInfo onSampleMethodInfo)
        {
            var dynMethod = new DynamicMethod(
                "OnSampleDyn",
                activitySamplingResultType,
                new[] { activityCreationOptionsType.MakeGenericType(activityContextType).MakeByRefType() },
                typeof(ActivityListener).Module,
                true);

            var il = dynMethod.GetILGenerator();
            il.EmitCall(OpCodes.Call, onSampleMethodInfo, null);
            il.Emit(OpCodes.Ret);

            return dynMethod.CreateDelegate(sampleActivityType.MakeGenericType(activityContextType));
        }

        public static Delegate CreateOnSampleUsingParentIdDelegate(Type activitySamplingResultType, Type activityCreationOptionsType, Type sampleActivityType, MethodInfo onSampleUsingParentIdMethodInfo)
        {
            var dynMethod = new DynamicMethod(
                "OnSampleUsingParentIdDyn",
                activitySamplingResultType,
                new[] { activityCreationOptionsType.MakeGenericType(typeof(string)).MakeByRefType() },
                typeof(ActivityListener).Module,
                true);

            var il = dynMethod.GetILGenerator();
            il.EmitCall(OpCodes.Call, onSampleUsingParentIdMethodInfo, null);
            il.Emit(OpCodes.Ret);

            return dynMethod.CreateDelegate(sampleActivityType.MakeGenericType(typeof(string)));
        }

        // Emits a new method on every call, so only for tests and benchmarks. Initialize() emits each method
        // once and binds it to every listener's handler.
        [TestingOnly]
        internal static Delegate CreateOnActivityStartedDelegate(Type activityType, ActivityShape shape, IActivityHandler handler)
            => BindActivityCallback(CreateOnActivityStartedMethod(activityType, shape), activityType, handler);

        [TestingOnly]
        internal static Delegate CreateOnActivityStoppedDelegate(Type activityType, ActivityShape shape, IActivityHandler handler)
            => BindActivityCallback(CreateOnActivityStoppedMethod(activityType, shape), activityType, handler);

        // Emits: (IActivityHandler handler, Activity activity) => callback(handler, new TProxy(activity))
        private static DynamicMethod CreateActivityCallbackMethod(string name, Type activityType, ActivityShape shape, MethodInfo callbackMethodInfo)
        {
            var dynMethod = new DynamicMethod(
                name,
                typeof(void),
                [typeof(IActivityHandler), activityType],
                typeof(ActivityListener).Module,
                true);

            var activityProxyType = GetActivityProxyType(shape);
            var proxyResult = DuckType.GetOrCreateProxyType(activityProxyType, activityType);
            var proxyType = proxyResult.ProxyType;
            if (proxyType is null)
            {
                ThrowHelper.ThrowNullReferenceException($"Resulting proxy type after ducktyping {activityType} is null");
            }

            var method = callbackMethodInfo.MakeGenericMethod(proxyType);
            var proxyTypeCtor = proxyType.GetConstructors()[0];

            var il = dynMethod.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Newobj, proxyTypeCtor);
            il.EmitCall(OpCodes.Call, method, null);
            il.Emit(OpCodes.Ret);

            return dynMethod;
        }

        private static Type GetActivityProxyType(ActivityShape shape)
        {
            System.Diagnostics.Debug.Assert(shape is ActivityShape.Activity5 or ActivityShape.Activity6, "Only the ActivityListener shapes use these delegates");
            return shape == ActivityShape.Activity6 ? typeof(IActivity6) : typeof(IActivity5);
        }
    }
}
