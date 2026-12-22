using System.Threading;

namespace IntelliTect.AspNetCore.SignalR.SqlServer
{
    /// <summary>
    /// Properties that telemetry filters and samplers can check to recognize the SQL Server backplane's own work.
    /// </summary>
    public static class SqlServerBackplane
    {
        private static readonly AsyncLocal<bool> _isReadingMessages = new();

        /// <summary>
        /// True in code that runs during the receiver's query for new messages, such as a tracer's hooks for that SQL command.
        /// </summary>
        public static bool IsReadingMessages
        {
            get => _isReadingMessages.Value;
            internal set => _isReadingMessages.Value = value;
        }
    }
}
