using Autofac;

namespace Maple2.Server.Core.Network;

public static class SessionRegistration {
    // The registration of a server's sessions, one per connection (Server<T> resolves them). The container does not own
    // them, because it keeps what it owns until it ends itself. A session is disposed by its own close or by the
    // server's stop.
    public static void RegisterSession<T>(this ContainerBuilder builder) where T : Session {
        builder.RegisterType<T>()
            .PropertiesAutowired()
            .AsSelf()
            .ExternallyOwned();
    }
}
