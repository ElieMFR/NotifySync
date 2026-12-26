using System.Reflection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using NotifySync;

// A Jellyfin server cut down to what NotificationManager asks of it: one library, its items, and
// the events the server raises. The plugin and its database are the real ones, in a temp folder.
internal sealed class FakeServer : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "notifysync-server-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, Delegate?> _events = new(StringComparer.Ordinal);
    private readonly Folder _library = new Folder { Id = Guid.NewGuid(), Name = "Media" };

    public FakeServer()
    {
        Directory.CreateDirectory(_root);
        var libraryManager = Stub<ILibraryManager>((method, args) =>
        {
            if (method.Name == "GetItemById")
            {
                var id = (Guid)args[0]!;
                return id == _library.Id ? _library : Items.FirstOrDefault(i => i.Id == id);
            }

            if (method.Name == "GetItemList")
            {
                var types = ((InternalItemsQuery)args[0]!).IncludeItemTypes;
                return (IReadOnlyList<BaseItem>)Items.Where(i => types.Any(t => t.ToString() == i.GetType().Name)).ToList();
            }

            return null;
        });
        BaseItem.LibraryManager = libraryManager;
        BaseItem.Logger = NullLogger<BaseItem>.Instance;

        var paths = Stub<IApplicationPaths>((method, _) => method.ReturnType == typeof(string) ? _root : null);
        Plugin = new Plugin(
            paths,
            Stub<IXmlSerializer>((_, _) => null),
            libraryManager,
            NullLoggerFactory.Instance,
            Stub<IUserDataManager>((_, _) => null),
            Stub<IServerConfigurationManager>((_, _) => null),
            Stub<IUserManager>((_, _) => null));
        Plugin.Configuration.EnabledLibraries.Add(_library.Id.ToString());
        Plugin.Configuration.EnableDeletedTracking = true;
    }

    public List<BaseItem> Items { get; } = new();

    public Plugin Plugin { get; }

    public NotificationManager Manager => Plugin.NotificationManager!;

    public Movie Film(string name, string path, long size, int minutesAgo = 0)
        => Put(new Movie { Id = Guid.NewGuid(), Name = name, ProductionYear = 2001, Path = path, Size = size }, minutesAgo);

    public Episode Episode(string series, int season, int number, string path, long size, int minutesAgo = 0)
        => Put(new Episode { Id = Guid.NewGuid(), Name = "Episode " + number, SeriesName = series, ParentIndexNumber = season, IndexNumber = number, Path = path, Size = size }, minutesAgo);

    public void Add(BaseItem item)
    {
        Raise("ItemAdded", item);
        Flush();
    }

    public void Remove(BaseItem item)
    {
        Items.Remove(item);
        Raise("ItemRemoved", item);
    }

    public void Update(BaseItem item)
    {
        Raise("ItemUpdated", item);
        Flush();
    }

    public NotificationItem? Card(BaseItem item)
        => Manager.GetRecentNotifications().FirstOrDefault(n => n.Id == item.Id.ToString());

    public void Dispose()
    {
        Plugin.Dispose();
        try { Directory.Delete(_root, true); } catch { /* the pooled connection may still hold the file */ }
    }

    private T Put<T>(T item, int minutesAgo)
        where T : BaseItem
    {
        item.ParentId = _library.Id;
        item.DateCreated = DateTime.UtcNow.AddMinutes(-minutesAgo);
        Items.Add(item);
        return item;
    }

    // What the server's timer does half a second after the last added item.
    private void Flush()
        => typeof(NotificationManager).GetMethod("ProcessBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Manager, new object?[] { null });

    private void Raise(string name, BaseItem item)
        => (_events.GetValueOrDefault(name) as EventHandler<ItemChangeEventArgs>)?.Invoke(this, new ItemChangeEventArgs { Item = item });

    private T Stub<T>(Func<MethodInfo, object?[], object?> answer)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, StubProxy>();
        ((StubProxy)(object)proxy).Answer = (method, args) =>
        {
            if (method.Name.StartsWith("add_", StringComparison.Ordinal))
            {
                var key = method.Name[4..];
                _events[key] = Delegate.Combine(_events.GetValueOrDefault(key), (Delegate)args[0]!);
                return null;
            }

            var result = answer(method, args);
            return result ?? Nothing(method.ReturnType);
        };
        return proxy;
    }

    // "Nothing" as a caller expects it: an empty list rather than null, zero for a number.
    private static object? Nothing(Type type)
    {
        if (type.IsGenericType && type.GetGenericArguments().Length == 1)
        {
            var item = type.GetGenericArguments()[0];
            if (type.IsAssignableFrom(item.MakeArrayType()))
            {
                return Array.CreateInstance(item, 0);
            }

            var list = typeof(List<>).MakeGenericType(item);
            if (type.IsAssignableFrom(list))
            {
                return Activator.CreateInstance(list);
            }
        }

        return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
    }

    public class StubProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Answer { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Answer(targetMethod!, args ?? Array.Empty<object?>());
    }
}
