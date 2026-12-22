using System;
using System.Collections.Generic;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Maple2.Server.Core.Modules;

// The deadline of a server's call to another server when the call sets none. Without one a call waits until the other
// server answers: one that hangs (stuck on its database, or a host gone from the network) held the caller's thread as
// long, and with it whatever that thread does next (the other channels' notices, a login). A call that runs out fails
// with DeadlineExceeded, which its caller handles as any other failed call; the other server may still carry it out.
// The Game server's own World calls have WorldCallDeadline instead.
public sealed class DefaultDeadline : Interceptor {
    // Calls to the World server: the World asks a channel in turn for some of them (up to 10 s for a room).
    // Its Disconnect answers once the kicked session's last save ended, on one or two channels at once.
    public static readonly DefaultDeadline World = new(TimeSpan.FromSeconds(10), new Dictionary<string, TimeSpan> {
        ["Disconnect"] = TimeSpan.FromMinutes(6),
    });

    // The World server's calls to a channel: notices and questions the channel answers from memory. Shorter than what
    // a Game server's field thread waits for the World (5 s), so a World call that tells the channels does not run out
    // there for one channel that hangs. The calls that do more get their own:
    //  - Field, TimeEvent: may load a map and make its room;
    //  - GameReset: reads the resets and goes over every session;
    //  - Disconnect: answered once the session's last save ended, longer than that channel's own wait for it.
    public static readonly DefaultDeadline Channel = new(TimeSpan.FromSeconds(3), new Dictionary<string, TimeSpan> {
        ["Field"] = TimeSpan.FromSeconds(10),
        ["TimeEvent"] = TimeSpan.FromSeconds(10),
        ["GameReset"] = TimeSpan.FromSeconds(10),
        ["Disconnect"] = TimeSpan.FromMinutes(5),
    });

    // Calls to the Login server: a heartbeat, and the character list, which it reads from the database.
    public static readonly DefaultDeadline Login = new(TimeSpan.FromSeconds(5), new Dictionary<string, TimeSpan>());

    public readonly TimeSpan Wait;
    // The calls with a value of their own, by method name.
    public readonly IReadOnlyDictionary<string, TimeSpan> Own;

    private DefaultDeadline(TimeSpan wait, IReadOnlyDictionary<string, TimeSpan> own) {
        Wait = wait;
        Own = own;
    }

    public TimeSpan WaitFor(string method) => Own.GetValueOrDefault(method, Wait);

    private ClientInterceptorContext<TRequest, TResponse> WithDeadline<TRequest, TResponse>(ClientInterceptorContext<TRequest, TResponse> context)
        where TRequest : class where TResponse : class {
        if (context.Options.Deadline != null) {
            return context;
        }
        return new ClientInterceptorContext<TRequest, TResponse>(context.Method, context.Host,
            context.Options.WithDeadline(DateTime.UtcNow + WaitFor(context.Method.Name)));
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(TRequest request, ClientInterceptorContext<TRequest, TResponse> context,
        BlockingUnaryCallContinuation<TRequest, TResponse> continuation) => continuation(request, WithDeadline(context));

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(TRequest request, ClientInterceptorContext<TRequest, TResponse> context,
        AsyncUnaryCallContinuation<TRequest, TResponse> continuation) => continuation(request, WithDeadline(context));
}
