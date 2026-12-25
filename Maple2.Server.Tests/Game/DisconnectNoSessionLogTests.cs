using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Server.Channel.Service;
using Maple2.Server.Game;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game;

// A login over a session whose client is gone makes the World server ask every channel for the character. A channel
// that does not have it answers so, which is expected: it was an error line on each channel for one such login.
[NonParallelizable] // Log.Logger is process wide
public class DisconnectNoSessionLogTests {
    private sealed class Sink(List<LogEvent> events) : ILogEventSink {
        public void Emit(LogEvent logEvent) {
            lock (events) events.Add(logEvent);
        }
    }

    [Test]
    public void ACharacterNotOnTheChannel_IsNoError() {
        var events = new List<LogEvent>();
        ILogger before = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new Sink(events)).CreateLogger();
        try {
            var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
            foreach (System.Reflection.FieldInfo field in typeof(GameServer).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)) {
                if (field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(ConcurrentDictionary<,>)) {
                    field.SetValue(server, Activator.CreateInstance(field.FieldType));
                }
            }
            var service = new ChannelService(server, null!, null!, null!, null!, null!);

            DisconnectResponse answer = service.Disconnect(new DisconnectRequest { CharacterId = 7001 }, null!).GetAwaiter().GetResult();

            Assert.That(answer.Success, Is.False);
            lock (events) {
                List<LogEvent> lines = events.Where(line => line.RenderMessage().Contains("7001")).ToList();
                Assert.That(lines, Has.Count.EqualTo(1));
                Assert.That(lines[0].Level, Is.EqualTo(LogEventLevel.Debug));
            }
        } finally {
            Log.Logger = before;
        }
    }
}
