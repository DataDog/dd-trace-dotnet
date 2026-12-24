// <copyright file="ActivityListener.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.Activity.Handlers;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;
using Datadog.Trace.Util;

namespace Datadog.Trace.Activity
{
    internal static class ActivityListener
    {
        private const int InitializationBackoffPerRetry = 10000;

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(ActivityListener));

        private static int _initializationRetries = 5;

        private static object[]? _activityListenerInstances;
        private static Func<object>? _getCurrentActivity;

        private static int _initialized;
        private static int _stopped;

        // Set once in Initialize() and never reset, so GetCurrentActivity() keeps working after StopListeners()
        private static ActivityShape _shape;

        internal static ActivityShape Shape => _shape;

        public static bool IsRunning
        {
            get
            {
                return Interlocked.CompareExchange(ref _initialized, 1, 1) == 1 &&
                       Interlocked.CompareExchange(ref _stopped, 0, 0) == 0;
            }
        }

        internal static object? GetCurrentActivityObject()
        {
            try
            {
                return _getCurrentActivity?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error calling Activity.Current");
            }

            return null;
        }

        public static IActivity? GetCurrentActivity()
        {
            var activity = GetCurrentActivityObject();

            if (activity is null)
            {
                return null;
            }

            return _shape switch
            {
                ActivityShape.Activity6 => activity.DuckAs<IActivity6>(),
                ActivityShape.Activity5 => activity.DuckAs<IActivity5>(),
                ActivityShape.Legacy => activity.DuckAs<IActivity>(),
                _ => null,
            };
        }

        public static void Initialize() => Initialize(CancellationToken.None);

        public static void Initialize(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _initialized, 1, 0) == 1)
            {
                return;
            }

            // Try to resolve System.Diagnostics.DiagnosticListener, System.Diagnostics.DiagnosticSource
            var diagnosticListenerType = Type.GetType("System.Diagnostics.DiagnosticListener, System.Diagnostics.DiagnosticSource", throwOnError: false);
            if (diagnosticListenerType is null)
            {
                // Because we cannot resolve the DiagnosticListener type we allow a later initialization.
                // For this case we are going to do some retries with a back-off.
                if (Interlocked.Decrement(ref _initializationRetries) > 0)
                {
                    _ = Task.Delay(InitializationBackoffPerRetry, cancellationToken).ContinueWith(
                        _ =>
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return;
                        }

                        Interlocked.Exchange(ref _initialized, 0);
                        Initialize(cancellationToken);
                    },
                        cancellationToken,
                        TaskContinuationOptions.None,
                        TaskScheduler.Default);
                }

                return;
            }

            // Initialize
            var diagnosticSourceAssemblyName = diagnosticListenerType.Assembly.GetName();
            Log.Information("DiagnosticSource: {DiagnosticSourceAssemblyNameFullName}", diagnosticSourceAssemblyName.FullName);

            var activityType = Type.GetType("System.Diagnostics.Activity, System.Diagnostics.DiagnosticSource", throwOnError: false);
            var version = diagnosticSourceAssemblyName.Version;

            // Check version: First version where the Activity objects has traceId and spanId
            if (version >= new Version(4, 0, 4))
            {
                if (activityType is null)
                {
                    Log.Error("The Activity type cannot be found.");
                    return;
                }

                // Set before the Activity.Current delegate, so a failure later in Initialize() cannot leave the delegate without a shape
                var shape = version.Major switch
                {
                    >= 6 => ActivityShape.Activity6,
                    5 => ActivityShape.Activity5,
                    _ => ActivityShape.Legacy,
                };
                _shape = shape;

                CreateCurrentActivityDelegates(activityType);
                ChangeActivityDefaultFormat(activityType);

                if (shape != ActivityShape.Legacy)
                {
                    // if Version >= 5 loaded (Uses ActivityListener implementation)
                    CreateActivityListenerInstance(activityType, shape);
                }
                else
                {
                    // if Version is 4.0.4 or greater (Uses DiagnosticListener implementation / Nuget version 4.6.0)
                    CreateDiagnosticSourceListenerInstance(diagnosticListenerType);
                }

                // Kick off the reconciliation sweep that bounds ActivityMappingById growth
                // when customer code creates Activities without calling Stop.
                ActivityHandlerCommon.StartReconciliationLoop();
                return;
            }

            Log.Information("An activity listener was found but version {Version} is not supported.", version?.ToString() ?? "(null)");

            static void CreateCurrentActivityDelegates(Type activityType)
            {
                // Create Activity.Current delegate.
                var activityCurrentMethodInfo = activityType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetMethod;
                if (activityCurrentMethodInfo is null)
                {
                    throw new NullReferenceException("Activity.Current property cannot be found in the Activity type.");
                }

                var activityCurrentDynMethod = new DynamicMethod("ActivityCurrent", typeof(object), Type.EmptyTypes, typeof(ActivityListener).Module, true);
                var activityCurrentDynMethodIl = activityCurrentDynMethod.GetILGenerator();
                activityCurrentDynMethodIl.EmitCall(OpCodes.Call, activityCurrentMethodInfo, null);
                activityCurrentDynMethodIl.Emit(OpCodes.Ret);
                _getCurrentActivity = (Func<object>)activityCurrentDynMethod.CreateDelegate(typeof(Func<object>));
            }

            static void ChangeActivityDefaultFormat(Type activityType)
            {
                // Change the default ID format to W3C (so traceid and spanid gets populated)
                var proxyResult = DuckType.GetOrCreateProxyType(typeof(IActivityFormat), activityType);
                if (!proxyResult.Success)
                {
                    Log.Error("Unable to create a duck type proxy to access Activity.DefaultIdFormat on {ActivityType}", activityType.AssemblyQualifiedName ?? "(null)");
                    return;
                }

                var activityFormat = proxyResult.CreateInstance<IActivityFormat>(null);
                activityFormat.DefaultIdFormat = ActivityIdFormat.W3C;
                ActivityHandlerCommon.SetActivityFormat(activityFormat);
            }
        }

        public static void StopListeners()
        {
            ActivityHandlerCommon.StopReconciliationLoop();

            // If there are activity listener instances we dispose the instances and clear them. There are none on the
            // DiagnosticListener path, or if the listeners were already stopped.
            if (Interlocked.Exchange(ref _activityListenerInstances, null) is { } listeners)
            {
                foreach (var listener in listeners)
                {
                    (listener as IDisposable)?.Dispose();
                }

                Interlocked.Exchange(ref _stopped, 1);
            }
        }

        private static void CreateActivityListenerInstance(Type activityType, ActivityShape shape)
        {
            var activityListenerType = Type.GetType("System.Diagnostics.ActivityListener, System.Diagnostics.DiagnosticSource", throwOnError: true)!;
            var activitySourceType = Type.GetType("System.Diagnostics.ActivitySource, System.Diagnostics.DiagnosticSource", throwOnError: true)!;
            var activityCreationOptionsType = Type.GetType("System.Diagnostics.ActivityCreationOptions`1, System.Diagnostics.DiagnosticSource", throwOnError: true)!;
            var activitySamplingResultType = Type.GetType("System.Diagnostics.ActivitySamplingResult, System.Diagnostics.DiagnosticSource", throwOnError: true)!;
            var activityContextType = Type.GetType("System.Diagnostics.ActivityContext, System.Diagnostics.DiagnosticSource", throwOnError: true)!;
            var sampleActivityType = Type.GetType("System.Diagnostics.SampleActivity`1, System.Diagnostics.DiagnosticSource", throwOnError: true)!;

            var onSampleMethodInfo = typeof(ActivityListenerHandler).GetMethod(nameof(ActivityListenerHandler.OnSample), BindingFlags.Static | BindingFlags.Public)!;
            var onSampleUsingParentIdMethodInfo = typeof(ActivityListenerHandler).GetMethod(nameof(ActivityListenerHandler.OnSampleUsingParentId), BindingFlags.Static | BindingFlags.Public)!;
            var onShouldListenToMethodInfo = typeof(ActivityListenerHandler).GetMethod(nameof(ActivityListenerHandler.OnActivitySourceShouldListenTo), BindingFlags.Static | BindingFlags.Public)!;

            Log.Information("Activity listener: {ActivityListenerType}", activityListenerType!.AssemblyQualifiedName ?? "(null)");

            var addActivityListenerMethodInfo = activitySourceType!.GetMethod("AddActivityListener", BindingFlags.Static | BindingFlags.Public);
            if (addActivityListenerMethodInfo is null)
            {
                ThrowHelper.ThrowNullReferenceException("ActivitySource.AddActivityListener method cannot be found.");
            }

            // Each method is emitted once, then bound to each listener's handler
            var onStartedMethod = ActivityListenerDelegatesBuilder.CreateOnActivityStartedMethod(activityType, shape);
            var onStoppedMethod = ActivityListenerDelegatesBuilder.CreateOnActivityStoppedMethod(activityType, shape);
            var onShouldListenToMethod = ActivityListenerDelegatesBuilder.CreateOnShouldListenToMethod(activitySourceType, onShouldListenToMethodInfo);
            var sampleDelegate = ActivityListenerDelegatesBuilder.CreateOnSampleDelegate(activitySamplingResultType, activityCreationOptionsType, activityContextType, sampleActivityType, onSampleMethodInfo);
            var sampleUsingParentIdDelegate = ActivityListenerDelegatesBuilder.CreateOnSampleUsingParentIdDelegate(activitySamplingResultType, activityCreationOptionsType, sampleActivityType, onSampleUsingParentIdMethodInfo);

            // One ActivityListener per handler (disabled sources aren't listened to at all). The runtime only invokes
            // the listeners that claimed a source in ShouldListenTo, and each source is claimed by at most one of
            // them, so callbacks go straight to the right handler, and each handler can choose how it's sampled.
            var listeners = new List<object>(ActivityHandlersRegister.Handlers.Length);
            try
            {
                foreach (var handler in ActivityHandlersRegister.Handlers)
                {
                    if (handler is DisableActivityHandler)
                    {
                        continue;
                    }

                    var activityListener = Activator.CreateInstance(activityListenerType)!;
                    listeners.Add(activityListener);

                    var activityListenerProxy = activityListener.DuckCast<IActivityListener>()!;
                    activityListenerProxy.ActivityStarted = ActivityListenerDelegatesBuilder.BindActivityCallback(onStartedMethod, activityType, handler);

                    if (handler.HandlesActivityStopped)
                    {
                        activityListenerProxy.ActivityStopped = ActivityListenerDelegatesBuilder.BindActivityCallback(onStoppedMethod, activityType, handler);
                    }

                    // A listener without sample callbacks contributes ActivitySamplingResult.None, so it never causes
                    // an Activity to be created, but still observes it if another listener does
                    if (handler.SampleActivities)
                    {
                        activityListenerProxy.Sample = sampleDelegate;
                        activityListenerProxy.SampleUsingParentId = sampleUsingParentIdDelegate;
                    }

                    activityListenerProxy.ShouldListenTo = ActivityListenerDelegatesBuilder.BindShouldListenTo(onShouldListenToMethod, activitySourceType, handler);

                    addActivityListenerMethodInfo.Invoke(null, [activityListener]);
                }
            }
            catch
            {
                // Don't leave a partially-wired set of listeners behind
                foreach (var listener in listeners)
                {
                    (listener as IDisposable)?.Dispose();
                }

                throw;
            }

            // Set the global field after calling the `AddActivityListener` method
            _activityListenerInstances = listeners.ToArray();
        }

        private static void CreateDiagnosticSourceListenerInstance(Type diagnosticListenerType)
        {
            Log.Information("DiagnosticListener listener: {DiagnosticListenerType}", diagnosticListenerType.AssemblyQualifiedName ?? "(null)");

            var observerDiagnosticListenerType = typeof(IObserver<>).MakeGenericType(diagnosticListenerType);

            // Initialize and subscribe to DiagnosticListener.AllListeners.Subscribe
            var diagnosticObserverType = CreateDiagnosticObserverType(diagnosticListenerType, observerDiagnosticListenerType);
            if (diagnosticObserverType is null)
            {
                throw new NullReferenceException("ActivityListener.CreateDiagnosticObserverType returned null.");
            }

            var diagnosticListenerInstance = Activator.CreateInstance(diagnosticObserverType);
            var allListenersPropertyInfo = diagnosticListenerType.GetProperty("AllListeners", BindingFlags.Public | BindingFlags.Static);
            if (allListenersPropertyInfo is null)
            {
                throw new NullReferenceException("DiagnosticListener.AllListeners method cannot be found.");
            }

            var subscribeMethodInfo = allListenersPropertyInfo.PropertyType.GetMethod("Subscribe", new[] { observerDiagnosticListenerType });
            subscribeMethodInfo?.Invoke(allListenersPropertyInfo.GetValue(null), new[] { diagnosticListenerInstance });
        }

        private static Type? CreateDiagnosticObserverType(Type diagnosticListenerType, Type observerDiagnosticListenerType)
        {
            var assemblyName = new AssemblyName("Datadog.DiagnosticObserverListener.Dynamic");
            assemblyName.Version = typeof(ActivityListener).Assembly.GetName().Version;
            var assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Run);
            var moduleBuilder = assemblyBuilder.DefineDynamicModule("MainModule");

            DuckType.EnsureTypeVisibility(moduleBuilder, typeof(ActivityListener));

            var typeBuilder = moduleBuilder.DefineType(
                "DiagnosticObserver",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.AutoClass | TypeAttributes.AnsiClass | TypeAttributes.BeforeFieldInit | TypeAttributes.AutoLayout | TypeAttributes.Sealed,
                typeof(object),
                new[] { observerDiagnosticListenerType });

            var methodAttributes = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig;

            // OnCompleted
            var onCompletedMethod = typeBuilder.DefineMethod("OnCompleted", methodAttributes, typeof(void), Type.EmptyTypes);
            var onCompletedMethodIl = onCompletedMethod.GetILGenerator();
            onCompletedMethodIl.Emit(OpCodes.Ret);

            // OnError
            var onErrorMethod = typeBuilder.DefineMethod("OnError", methodAttributes, typeof(void), new[] { typeof(Exception) });
            var onErrorMethodIl = onErrorMethod.GetILGenerator();
            onErrorMethodIl.Emit(OpCodes.Ret);

            // OnNext
            var onSetListenerMethodInfo = typeof(DiagnosticObserverListener).GetMethod(nameof(DiagnosticObserverListener.OnSetListener), BindingFlags.Static | BindingFlags.Public)!;
            var onNextMethod = typeBuilder.DefineMethod("OnNext", methodAttributes, typeof(void), new[] { diagnosticListenerType });
            var onNextMethodIl = onNextMethod.GetILGenerator();
            onNextMethodIl.Emit(OpCodes.Ldarg_1);
            onNextMethodIl.EmitCall(OpCodes.Call, onSetListenerMethodInfo, null);
            onNextMethodIl.Emit(OpCodes.Ret);

            return typeBuilder.CreateTypeInfo()?.AsType();
        }
    }
}
