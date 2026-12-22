using System;
using System.Reflection;

namespace IntelliTect.AspNetCore.SignalR.SqlServer.Internal
{
    /// <summary>
    /// Turns off OpenTelemetry instrumentation for a block of code, when the app uses the OpenTelemetry SDK.
    /// </summary>
    internal static class OpenTelemetrySuppression
    {
        // SuppressInstrumentationScope is in the SDK package, which libraries shouldn't reference.
        private static readonly Func<bool, IDisposable>? _begin = FindBegin();

        /// <summary>
        /// Turns off instrumentation until the result is disposed. Returns null when the OpenTelemetry SDK isn't loaded.
        /// </summary>
        public static IDisposable? Begin() => _begin?.Invoke(true);

        private static Func<bool, IDisposable>? FindBegin()
        {
            try
            {
                return Type.GetType("OpenTelemetry.SuppressInstrumentationScope, OpenTelemetry", throwOnError: false)
                    ?.GetMethod("Begin", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null)
                    ?.CreateDelegate<Func<bool, IDisposable>>();
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
