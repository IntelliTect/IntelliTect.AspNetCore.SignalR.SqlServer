using IntelliTect.AspNetCore.SignalR.SqlServer.Internal;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry;
using OpenTelemetry.Trace;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions.Enums;

namespace IntelliTect.AspNetCore.SignalR.SqlServer.Tests
{
    // SqlClient instrumentation listens to the whole process, so other tests' queries would land in these traces.
    [NotInParallel]
    public class SqlServerTracingTests
    {
        private const string ReceiveSelect = "SELECT [PayloadId], [Payload], [InsertedOn] FROM [SignalR].";

        // Aspire sets OTEL_TRACES_SAMPLER=always_on, which records every span, even under an unsampled parent.
        [Test]
        [Arguments(SqlServerMessageMode.Polling, false)]
        [Arguments(SqlServerMessageMode.Polling, true)]
        [Arguments(SqlServerMessageMode.ServiceBroker, false)]
        [Arguments(SqlServerMessageMode.ServiceBroker, true)]
        public async Task ReadsHaveNoSpans_AndMessagesAreProcessedInReceiveSpan(SqlServerMessageMode mode, bool alwaysOnSampler)
        {
            await SqlServerEndToEndTests.CreateDatabaseAsync();

            var spans = new List<Activity>();
            using var tracerProvider = CreateTracerProvider(spans, alwaysOnSampler);

            var options = new SqlServerOptions
            {
                ConnectionString = SqlServerEndToEndTests.connectionString,
                AutoEnableServiceBroker = mode == SqlServerMessageMode.ServiceBroker,
                Mode = mode,
            };
            var prefix = "Tracing_" + mode;
            var tableName = prefix + "_0";
            await new SqlInstaller(options, NullLogger.Instance, prefix, prefix).Install();

            var receiver = new SqlReceiver(options, NullLogger.Instance, tableName, "TestHub");
            var handlerActivity = new TaskCompletionSource<Activity?>(TaskCreationOptions.RunContinuationsAsynchronously);

            // The first hub call of a request can start the receiver, so start it inside a span.
            var ambient = new Activity("Ambient").Start();
            var receiverTask = receiver.Start((_, _) =>
            {
                handlerActivity.TrySetResult(Activity.Current);
                return Task.CompletedTask;
            });
            ambient.Stop();

            // Let the receiver run idle reads.
            await Task.Delay(500);

            await new SqlSender(options, NullLogger.Instance, tableName, "TestHub").Send(new byte[] { 1, 2, 3 });
            var activity = await handlerActivity.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await Task.Delay(50);
            receiver.Dispose();
            await receiverTask;
            tracerProvider.ForceFlush();

            await Assert.That(activity).IsNotNull();
            await Assert.That(activity!.OperationName).IsEqualTo("SignalR.SqlServer.Receive");
            await Assert.That(activity.Kind).IsEqualTo(ActivityKind.Consumer);
            await Assert.That(activity.Recorded).IsTrue();
            await Assert.That(activity.ParentSpanId).IsEqualTo(default(ActivitySpanId));
            await Assert.That(activity.GetTagItem("signalr.sql.row_count")).IsEqualTo(1);
            await Assert.That(spans).Contains(activity);

            // The Start span's query is recorded with its text, so SqlClient instrumentation is working.
            await Assert.That(spans.Any(s => QueryText(s)?.Contains($"[{tableName}_Id]") == true)).IsTrue();
            await Assert.That(spans.Where(s => QueryText(s)?.StartsWith(ReceiveSelect + $"[{tableName}]") == true)).IsEmpty();
            await Assert.That(spans.Where(s => s.OperationName is "SignalR.SqlServer.Poll" or "SignalR.SqlServer.Listen")).IsEmpty();
        }

        [Test]
        [Arguments(SqlServerMessageMode.Polling, "SignalR.SqlServer.Poll")]
        [Arguments(SqlServerMessageMode.ServiceBroker, "SignalR.SqlServer.Listen")]
        public async Task TraceReads_GivesEachReadASpan_WithItsQueryUnderIt(SqlServerMessageMode mode, string expectedName)
        {
            await SqlServerEndToEndTests.CreateDatabaseAsync();

            var spans = new List<Activity>();
            using var tracerProvider = CreateTracerProvider(spans);

            var options = new SqlServerOptions
            {
                ConnectionString = SqlServerEndToEndTests.connectionString,
                AutoEnableServiceBroker = mode == SqlServerMessageMode.ServiceBroker,
                Mode = mode,
                TraceReads = true,
            };
            var prefix = "Tracing_TraceReads_" + mode;
            var tableName = prefix + "_0";
            await new SqlInstaller(options, NullLogger.Instance, prefix, prefix).Install();

            var receiver = new SqlReceiver(options, NullLogger.Instance, tableName, "TestHub");
            var handlerActivity = new TaskCompletionSource<Activity?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverTask = receiver.Start((_, _) =>
            {
                handlerActivity.TrySetResult(Activity.Current);
                return Task.CompletedTask;
            });
            await Task.Delay(500);

            await new SqlSender(options, NullLogger.Instance, tableName, "TestHub").Send(new byte[] { 1 });
            var activity = await handlerActivity.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await Task.Delay(50);
            receiver.Dispose();
            await receiverTask;
            tracerProvider.ForceFlush();

            var reads = spans.Where(s => s.OperationName == expectedName).ToList();
            await Assert.That(reads).IsNotEmpty();
            await Assert.That(reads.All(r => r.ParentSpanId == default)).IsTrue();

            var readIds = reads.Select(r => r.SpanId).ToHashSet();
            var selects = spans.Where(s => QueryText(s)?.StartsWith(ReceiveSelect + $"[{tableName}]") == true).ToList();
            await Assert.That(selects.Count).IsEqualTo(reads.Count);
            await Assert.That(selects.All(s => readIds.Contains(s.ParentSpanId))).IsTrue();

            await Assert.That(activity!.OperationName).IsEqualTo("SignalR.SqlServer.Receive");
            var parentRead = await Assert.That(reads.Where(r => r.SpanId == activity.ParentSpanId)).HasSingleItem();
            await Assert.That(parentRead!.GetTagItem("signalr.sql.row_count")).IsEqualTo(1);
        }

        [Test]
        public async Task IsReadingMessages_IsTrueOnlyDuringTheReceiversQuery()
        {
            await SqlServerEndToEndTests.CreateDatabaseAsync();

            var spans = new List<Activity>();
            using var tracerProvider = CreateTracerProvider(spans, processor: new RecordIsReadingMessages());

            // Without suppression, so SqlClient's spans for the reads are created and the processor sees them.
            var options = new SqlServerOptions
            {
                ConnectionString = SqlServerEndToEndTests.connectionString,
                Mode = SqlServerMessageMode.Polling,
                TraceReads = true,
            };
            var prefix = "Tracing_IsReadingMessages";
            var tableName = prefix + "_0";
            await new SqlInstaller(options, NullLogger.Instance, prefix, prefix).Install();

            var receiver = new SqlReceiver(options, NullLogger.Instance, tableName, "TestHub");
            var inHandler = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverTask = receiver.Start((_, _) =>
            {
                inHandler.TrySetResult(SqlServerBackplane.IsReadingMessages);
                return Task.CompletedTask;
            });
            await Task.Delay(150);

            await new SqlSender(options, NullLogger.Instance, tableName, "TestHub").Send(new byte[] { 1 });
            var isReadingInHandler = await inHandler.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await Task.Delay(50);
            receiver.Dispose();
            await receiverTask;
            tracerProvider.ForceFlush();

            var sqlSpans = spans.Where(s => QueryText(s) != null).ToList();
            var reads = sqlSpans.Where(s => QueryText(s)!.StartsWith(ReceiveSelect + $"[{tableName}]")).ToList();
            await Assert.That(reads).IsNotEmpty();
            await Assert.That(reads.All(s => s.GetTagItem("test.is_reading_messages") is true)).IsTrue();
            await Assert.That(sqlSpans.Except(reads).Any(s => s.GetTagItem("test.is_reading_messages") is true)).IsFalse();
            await Assert.That(isReadingInHandler).IsFalse();
        }

        private sealed class RecordIsReadingMessages : BaseProcessor<Activity>
        {
            public override void OnStart(Activity activity)
                => activity.SetTag("test.is_reading_messages", SqlServerBackplane.IsReadingMessages);
        }

        [Test]
        public async Task HandlerException_IsRecordedOnReceiveSpan()
        {
            await SqlServerEndToEndTests.CreateDatabaseAsync();

            var spans = new List<Activity>();
            using var tracerProvider = CreateTracerProvider(spans);

            var options = new SqlServerOptions
            {
                ConnectionString = SqlServerEndToEndTests.connectionString,
                Mode = SqlServerMessageMode.Polling,
            };
            var prefix = "Tracing_HandlerException";
            var tableName = prefix + "_0";
            await new SqlInstaller(options, NullLogger.Instance, prefix, prefix).Install();

            var receiver = new SqlReceiver(options, NullLogger.Instance, tableName, "TestHub");
            var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverTask = receiver.Start((_, _) =>
            {
                handled.TrySetResult();
                throw new InvalidOperationException("Handler failed");
            });
            await Task.Delay(150);

            await new SqlSender(options, NullLogger.Instance, tableName, "TestHub").Send(new byte[] { 1 });
            await handled.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await Task.Delay(50);
            receiver.Dispose();
            await receiverTask;
            tracerProvider.ForceFlush();

            var receive = await Assert.That(spans.Where(s => s.OperationName == "SignalR.SqlServer.Receive")).HasSingleItem();
            await Assert.That(receive!.Status).IsEqualTo(ActivityStatusCode.Error);
            await Assert.That(receive.StatusDescription).IsEqualTo("Handler failed");
            var exception = await Assert.That(receive.Events.Where(e => e.Name == "exception")).HasSingleItem();
            await Assert.That(exception.Tags.First(t => t.Key == "exception.type").Value).IsEqualTo(typeof(InvalidOperationException).FullName);
        }

        [Test]
        [Arguments(SqlServerMessageMode.Polling, "SignalR.SqlServer.Poll")]
        [Arguments(SqlServerMessageMode.ServiceBroker, "SignalR.SqlServer.Listen")]
        public async Task FailedRead_IsRecordedAsErrorSpan(SqlServerMessageMode mode, string expectedName)
        {
            await SqlServerEndToEndTests.CreateDatabaseAsync();

            var spans = new List<Activity>();
            using var tracerProvider = CreateTracerProvider(spans);

            var options = new SqlServerOptions
            {
                ConnectionString = SqlServerEndToEndTests.connectionString,
                AutoEnableServiceBroker = mode == SqlServerMessageMode.ServiceBroker,
                Mode = mode,
            };
            var prefix = "Tracing_FailedRead_" + mode;
            var tableName = prefix + "_0";
            await new SqlInstaller(options, NullLogger.Instance, prefix, prefix).Install();

            // Keep the ID table, so the receiver starts, but drop the table it polls.
            using (var connection = new SqlConnection(options.ConnectionString))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = $"DROP TABLE [SignalR].[{tableName}]";
                await command.ExecuteNonQueryAsync();
            }

            var receiver = new SqlReceiver(options, NullLogger.Instance, tableName, "TestHub");
            var receiverTask = receiver.Start((_, _) => Task.CompletedTask);
            await Task.Delay(500);

            receiver.Dispose();
            try
            {
                await receiverTask;
            }
            catch (OperationCanceledException)
            {
                // Disposing during the notification loop's delay after an error cancels the receiver's task.
            }
            tracerProvider.ForceFlush();

            var failures = spans.Where(s => s.OperationName == expectedName).ToList();
            await Assert.That(failures).IsNotEmpty();
            foreach (var failure in failures)
            {
                await Assert.That(failure.Status).IsEqualTo(ActivityStatusCode.Error);
                await Assert.That(failure.ParentSpanId).IsEqualTo(default(ActivitySpanId));
                await Assert.That(failure.Events.Any(e => e.Name == "exception")).IsTrue();
            }
        }

        [Test]
        [Arguments(SqlServerMessageMode.Polling)]
        [Arguments(SqlServerMessageMode.ServiceBroker)]
        public async Task RowsFromOneRead_ShareOneReceiveSpan(SqlServerMessageMode mode)
        {
            await SqlServerEndToEndTests.CreateDatabaseAsync();

            var spans = new List<Activity>();
            using var tracerProvider = CreateTracerProvider(spans);

            var options = new SqlServerOptions
            {
                ConnectionString = SqlServerEndToEndTests.connectionString,
                AutoEnableServiceBroker = mode == SqlServerMessageMode.ServiceBroker,
                Mode = mode,
            };
            var prefix = "Tracing_Batch_" + mode;
            var tableName = prefix + "_0";
            await new SqlInstaller(options, NullLogger.Instance, prefix, prefix).Install();

            var receiver = new SqlReceiver(options, NullLogger.Instance, tableName, "TestHub");
            var handlerActivities = new ConcurrentQueue<Activity?>();
            var firstReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverTask = receiver.Start(async (_, _) =>
            {
                handlerActivities.Enqueue(Activity.Current);
                if (handlerActivities.Count == 1)
                {
                    firstReceived.TrySetResult();
                    await releaseFirst.Task;
                }
                else if (handlerActivities.Count == 4)
                {
                    allReceived.TrySetResult();
                }
            });
            await Task.Delay(150);

            var sender = new SqlSender(options, NullLogger.Instance, tableName, "TestHub");
            await sender.Send(new byte[] { 1 });
            await firstReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // These arrive while the handler is still busy with the first message, so the receiver's next read returns all three.
            for (var i = 0; i < 3; i++)
            {
                await sender.Send(new byte[] { 2 });
            }
            releaseFirst.SetResult();
            await allReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await Task.Delay(50);
            receiver.Dispose();
            await receiverTask;
            tracerProvider.ForceFlush();

            var receives = spans.Where(s => s.OperationName == "SignalR.SqlServer.Receive").ToList();
            await Assert.That(receives.Select(s => s.GetTagItem("signalr.sql.row_count")))
                .IsEquivalentTo(new object?[] { 1, 3 }, CollectionOrdering.Matching);
            await Assert.That(handlerActivities.Select(a => a?.SpanId))
                .IsEquivalentTo(new ActivitySpanId?[] { receives[0].SpanId, receives[1].SpanId, receives[1].SpanId, receives[1].SpanId }, CollectionOrdering.Matching);
        }

        [Test]
        public async Task SkippedPayloadIds_AddMissedMessagesEvent()
        {
            await SqlServerEndToEndTests.CreateDatabaseAsync();

            var spans = new List<Activity>();
            using var tracerProvider = CreateTracerProvider(spans);

            var options = new SqlServerOptions
            {
                ConnectionString = SqlServerEndToEndTests.connectionString,
                Mode = SqlServerMessageMode.Polling,
            };
            var prefix = "Tracing_MissedMessages";
            var tableName = prefix + "_0";
            await new SqlInstaller(options, NullLogger.Instance, prefix, prefix).Install();

            var receiver = new SqlReceiver(options, NullLogger.Instance, tableName, "TestHub");
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverTask = receiver.Start((_, _) =>
            {
                received.TrySetResult();
                return Task.CompletedTask;
            });
            await Task.Delay(150);

            // Advance the ID by 3 but write only the last payload, as if two messages were lost.
            long payloadId;
            using (var connection = new SqlConnection(options.ConnectionString))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = $@"
                    DECLARE @Id bigint;
                    UPDATE [SignalR].[{tableName}_Id] SET @Id = [PayloadId] = [PayloadId] + 3;
                    INSERT INTO [SignalR].[{tableName}] ([PayloadId], [Payload], [InsertedOn]) VALUES (@Id, 0x01, GETDATE());
                    SELECT @Id;";
                payloadId = (long)(await command.ExecuteScalarAsync())!;
            }
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await Task.Delay(50);
            receiver.Dispose();
            await receiverTask;
            tracerProvider.ForceFlush();

            var receive = await Assert.That(spans.Where(s => s.OperationName == "SignalR.SqlServer.Receive")).HasSingleItem();
            var missed = await Assert.That(receive!.Events.Where(e => e.Name == "signalr.sql.missed_messages")).HasSingleItem();
            await Assert.That(missed.Tags.First(t => t.Key == "signalr.sql.expected_payload_id").Value).IsEqualTo(payloadId - 2);
            await Assert.That(missed.Tags.First(t => t.Key == "signalr.sql.payload_id").Value).IsEqualTo(payloadId);
        }

        [Test]
        public async Task ServiceBrokerDisabled_AddsEventToStartSpan_AndFallsBackToPolling()
        {
            await SqlServerEndToEndTests.CreateDatabaseAsync();
            var connectionString = await CreateDatabaseWithoutServiceBrokerAsync();

            var spans = new List<Activity>();
            using var tracerProvider = CreateTracerProvider(spans);

            var options = new SqlServerOptions
            {
                ConnectionString = connectionString,
                Mode = SqlServerMessageMode.ServiceBroker | SqlServerMessageMode.Polling,
            };
            var prefix = "Tracing_NoBroker";
            var tableName = prefix + "_0";
            await new SqlInstaller(options, NullLogger.Instance, prefix, prefix).Install();

            var receiver = new SqlReceiver(options, NullLogger.Instance, tableName, "TestHub");
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverTask = receiver.Start((_, _) =>
            {
                received.TrySetResult();
                return Task.CompletedTask;
            });
            await Task.Delay(150);

            await new SqlSender(options, NullLogger.Instance, tableName, "TestHub").Send(new byte[] { 1 });
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await Task.Delay(50);
            receiver.Dispose();
            await receiverTask;
            tracerProvider.ForceFlush();

            var start = await Assert.That(spans.Where(s => s.OperationName == "SignalR.SqlServer.Start")).HasSingleItem();
            await Assert.That(start!.Events.Select(e => e.Name)).Contains("signalr.sql.service_broker_unavailable");
            await Assert.That(spans.Where(s => s.OperationName == "SignalR.SqlServer.Receive")).HasSingleItem();
        }

        private static async Task<string> CreateDatabaseWithoutServiceBrokerAsync()
        {
            var builder = new SqlConnectionStringBuilder(SqlServerEndToEndTests.connectionString);
            var databaseName = builder.InitialCatalog + "_NoBroker";
            var master = new SqlConnectionStringBuilder(builder.ConnectionString) { InitialCatalog = "master" };

            using (var connection = new SqlConnection(master.ConnectionString))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = $"IF DB_ID('{databaseName}') IS NULL CREATE DATABASE [{databaseName}];";
                await command.ExecuteNonQueryAsync();
                command.CommandText = $@"IF EXISTS (SELECT * FROM sys.databases WHERE name = '{databaseName}' AND is_broker_enabled = 1)
                    ALTER DATABASE [{databaseName}] SET DISABLE_BROKER WITH ROLLBACK IMMEDIATE;";
                await command.ExecuteNonQueryAsync();
            }

            builder.InitialCatalog = databaseName;
            return builder.ConnectionString;
        }

        private static TracerProvider CreateTracerProvider(List<Activity> spans, bool alwaysOnSampler = false, BaseProcessor<Activity>? processor = null)
        {
            var builder = Sdk.CreateTracerProviderBuilder()
                .AddSource("IntelliTect.AspNetCore.SignalR.SqlServer")
                .AddSqlClientInstrumentation();
            if (processor != null)
            {
                builder.AddProcessor(processor);
            }
            builder.AddInMemoryExporter(spans);
            if (alwaysOnSampler)
            {
                builder.SetSampler(new AlwaysOnSampler());
            }
            return builder.Build();
        }

        private static string? QueryText(Activity activity)
            => (activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) as string;
    }
}
