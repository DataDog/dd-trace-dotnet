// <copyright file="TracerProviderBuilderIntegration.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.ComponentModel;
using System.Reflection;
using System.Reflection.Emit;
using Datadog.Trace.Activity.DuckTypes;
using Datadog.Trace.ClrProfiler.CallTarget;
using Datadog.Trace.Configuration;
using Datadog.Trace.DuckTyping;
using Datadog.Trace.Logging;

namespace Datadog.Trace.ClrProfiler.AutoInstrumentation.OpenTelemetry
{
    /// <summary>
    /// OpenTelemetry.Trace.TracerProviderBuilderExtensions.Build calltarget instrumentation,
    /// aka Sdk.CreateTracerProviderBuilder().Build()
    /// </summary>
    [InstrumentMethod(
        AssemblyName = "OpenTelemetry",
        TypeName = "OpenTelemetry.Trace.TracerProviderBuilderExtensions",
        MethodName = "Build",
        ReturnTypeName = "OpenTelemetry.Trace.TracerProvider",
        ParameterTypeNames = new[] { "OpenTelemetry.Trace.TracerProviderBuilder" },
        MinimumVersion = "1.0.0",
        MaximumVersion = "1.0.0",
        IntegrationName = IntegrationName)]
    [Browsable(false)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class TracerProviderBuilderIntegration
    {
        internal const string IntegrationName = nameof(Configuration.IntegrationId.OpenTelemetry);
        internal const IntegrationId IntegrationId = Configuration.IntegrationId.OpenTelemetry;

        private static readonly IDatadogLogger Log = DatadogLogging.GetLoggerFor(typeof(TracerProviderBuilderIntegration));

        /// <summary>
        /// OnMethodBegin callback
        /// </summary>
        /// <typeparam name="TTarget">Type of the target, OpenTelemetry.Trace.TracerProviderBuilderExtensions</typeparam>
        /// <typeparam name="TTracerProviderBuilder">Type of the TracerProviderBuilder</typeparam>
        /// <param name="instance">Instance value, aka `this` of the instrumented method. Always null, as the method is static.</param>
        /// <param name="tracerProviderBuilder">The TracerProviderBuilder instance.</param>
        /// <returns>Calltarget state value</returns>
        internal static CallTargetState OnMethodBegin<TTarget, TTracerProviderBuilder>(TTarget instance, TTracerProviderBuilder tracerProviderBuilder)
        {
            // Build is a public static extension method, so it can be called with a null builder
            if (tracerProviderBuilder is not null
             && Tracer.Instance.CurrentTraceSettings.Settings.IsIntegrationEnabled(IntegrationId)
             && Cache<TTarget>.AddProcessorMethod is { } addProcessorMethod
             && Cache<TTarget>.ProcessorType is { } processorType)
            {
                // This only runs once per provider, so a one-off reflection call is cheaper overall than emitting and
                // JIT-compiling a DynamicMethod, which we wouldn't reuse
                addProcessorMethod.Invoke(null, [tracerProviderBuilder, Activator.CreateInstance(processorType)]);
            }

            return CallTargetState.GetDefault();
        }

        /// <summary>
        /// Resolves the OpenTelemetry types from the assembly that declares the instrumented method, so each copy of
        /// OpenTelemetry loaded in the process gets a processor built against its own types.
        /// </summary>
        private static class Cache<TTarget>
        {
            internal static readonly MethodInfo? AddProcessorMethod;
            internal static readonly Type? ProcessorType;

            static Cache()
            {
                try
                {
                    // AddProcessor's BaseProcessor<Activity> parameter is already closed over the Activity type this
                    // copy of OpenTelemetry was compiled against
                    if (GetAddProcessorMethod(typeof(TTarget)) is not { } addProcessorMethod)
                    {
                        Log.Warning("Unable to add OpenTelemetry resource attributes to spans: the AddProcessor method was not found on {Type}", typeof(TTarget).FullName);
                        return;
                    }

                    var baseProcessorOfActivityType = addProcessorMethod.GetParameters()[1].ParameterType;
                    var activityType = baseProcessorOfActivityType.GetGenericArguments()[0];

                    ProcessorType = CreateProcessorType(baseProcessorOfActivityType, activityType);
                    AddProcessorMethod = ProcessorType is null ? null : addProcessorMethod;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Unable to add OpenTelemetry resource attributes to spans: error creating the processor");
                    AddProcessorMethod = null;
                    ProcessorType = null;
                }
            }

            /// <summary>
            /// Finds the <c>AddProcessor(this TracerProviderBuilder, BaseProcessor&lt;Activity&gt;)</c> extension method, which is
            /// defined on the same type as the instrumented <c>Build</c> method.
            /// </summary>
            private static MethodInfo? GetAddProcessorMethod(Type builderExtensionsType)
            {
                // Skip the AddProcessor<T>() and AddProcessor(Func<IServiceProvider, BaseProcessor<Activity>>) overloads
                foreach (var method in builderExtensionsType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (method.Name == "AddProcessor"
                     && !method.IsGenericMethodDefinition
                     && method.GetParameters() is { Length: 2 } parameters
                     && parameters[1].ParameterType is { IsGenericType: true } processorType
                     && processorType.GetGenericTypeDefinition().FullName == "OpenTelemetry.BaseProcessor`1")
                    {
                        return method;
                    }
                }

                return null;
            }

            private static Type? CreateProcessorType(Type baseProcessorOfActivityType, Type activityType)
            {
                // The OpenTelemetry SDK requires DiagnosticSource 5.0+, so the Activity always has at least the IActivity5 shape.
                // Passing the struct proxy to a generic helper avoids boxing it on every Activity start.
                var activityProxyResult = DuckType.GetOrCreateProxyType(typeof(IActivity5), activityType);
                if (!activityProxyResult.CanCreate() || activityProxyResult.ProxyType is not { } activityProxyType)
                {
                    return null;
                }

                var activityProxyCtor = activityProxyType.GetConstructors()[0];

                var assemblyName = new AssemblyName("Datadog.OpenTelemetry.Dynamic");
                assemblyName.Version = typeof(TracerProviderBuilderIntegration).Assembly.GetName().Version;
                var assemblyBuilder = AssemblyBuilder.DefineDynamicAssembly(assemblyName, AssemblyBuilderAccess.Run);
                var moduleBuilder = assemblyBuilder.DefineDynamicModule("MainModule");

                DuckType.EnsureTypeVisibility(moduleBuilder, typeof(TracerProviderBuilderIntegration));

                var typeBuilder = moduleBuilder.DefineType(
                    $"{typeof(TracerProviderBuilderIntegration).Namespace}.ResourceAttributeProcessor",
                    TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.AutoClass | TypeAttributes.AnsiClass | TypeAttributes.BeforeFieldInit | TypeAttributes.AutoLayout | TypeAttributes.Sealed,
                    parent: baseProcessorOfActivityType,
                    interfaces: null);

                var methodAttributes = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig;

                // Caches the tags for the provider's Resource, which is fixed once the provider is built
                var resourceTagsField = typeBuilder.DefineField("_resourceTags", typeof(ResourceTags), FieldAttributes.Private);

                // OnStart
                var onStartHelperMethodInfo = typeof(ResourceAttributeProcessorHelper)
                                             .GetMethod(nameof(ResourceAttributeProcessorHelper.OnStart), BindingFlags.Static | BindingFlags.Public)!
                                             .MakeGenericMethod(activityProxyType);
                var onStartMethod = typeBuilder.DefineMethod("OnStart", methodAttributes, typeof(void), [activityType]);
                var onStartMethodIl = onStartMethod.GetILGenerator();
                onStartMethodIl.Emit(OpCodes.Ldarg_0);
                onStartMethodIl.Emit(OpCodes.Ldarg_0);
                onStartMethodIl.Emit(OpCodes.Ldflda, resourceTagsField);
                onStartMethodIl.Emit(OpCodes.Ldarg_1);
                onStartMethodIl.Emit(OpCodes.Newobj, activityProxyCtor);
                onStartMethodIl.EmitCall(OpCodes.Call, onStartHelperMethodInfo, null);
                onStartMethodIl.Emit(OpCodes.Ret);

                return typeBuilder.CreateTypeInfo()?.AsType();
            }
        }
    }
}
