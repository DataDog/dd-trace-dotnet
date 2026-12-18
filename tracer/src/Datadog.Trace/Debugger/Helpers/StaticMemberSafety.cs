// <copyright file="StaticMemberSafety.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2017 Datadog, Inc.
// </copyright>

#nullable enable

using System;
using System.Reflection;

namespace Datadog.Trace.Debugger.Helpers
{
    internal static class StaticMemberSafety
    {
        // MethodImplAttributes.Async (.NET 10+). A runtime-async method can resume on another thread.
        private const MethodImplAttributes RuntimeAsyncMethodImpl = (MethodImplAttributes)0x2000;

        /// <summary>
        /// Returns true if reading the static member neither runs its declaring type's initializer (customer code) nor waits for it. <paramref name="initializedType"/> comes from <see cref="GetInitializedDeclaringType"/>.
        /// </summary>
        public static bool CanReadStaticMember(MemberInfo memberInfo, Type? initializedType = null)
        {
            var declaringType = memberInfo.DeclaringType;
            return declaringType is not null && (declaringType == initializedType || declaringType.TypeInitializer is null);
        }

        /// <summary>
        /// Returns the declaring type of <paramref name="executingMethod"/> if its initializer finished, or this thread is running it, before the method started on this thread; otherwise null.
        /// </summary>
        public static Type? GetInitializedDeclaringType(MethodBase? executingMethod)
        {
            // Without beforefieldinit (an explicit static constructor in C#), the runtime finishes the type initializer before a static
            // method or a value type's instance method starts, but not before a class's instance method.
            if (executingMethod?.DeclaringType is not { } type
             || (type.Attributes & TypeAttributes.BeforeFieldInit) != 0
             || !(executingMethod.IsStatic || type.IsValueType)
             || (executingMethod.MethodImplementationFlags & RuntimeAsyncMethodImpl) != 0)
            {
                return null;
            }

            return type;
        }

        public static object? GetRawConstantValue(FieldInfo field)
        {
            var value = field.GetRawConstantValue();
            return value is not null && field.FieldType.IsEnum ? Enum.ToObject(field.FieldType, value) : value;
        }
    }
}
