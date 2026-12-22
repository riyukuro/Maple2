using System;
using System.Linq;
using System.Threading.Tasks;
using Caching;

namespace Maple2.Server.Tests.Database;

// The cache behind every metadata storage.
public class LRUCacheTests {
    private sealed class Key(int id) : IEquatable<Key> {
        public static int Compared;
        private readonly int id = id;

        public bool Equals(Key? other) {
            Compared++;
            return other?.id == id;
        }

        public override bool Equals(object? obj) => Equals(obj as Key);
        public override int GetHashCode() => id;
    }

    // Every item lookup of every field compared the key with up to all 38,000 item ids held.
    [Test]
    public void AHitDoesNotLookThroughTheWholeCache() {
        var cache = new LRUCache<Key, int>(5000, 250);
        for (int i = 0; i < 5000; i++) {
            cache.AddReplace(new Key(i), i);
        }

        Key.Compared = 0;
        Assert.That(cache.TryGet(new Key(4999), out int value), Is.True);
        Assert.That(value, Is.EqualTo(4999));
        Assert.That(Key.Compared, Is.LessThan(20));
    }

    [Test]
    public void AFullCacheDropsTheLeastRecentlyUsed() {
        var cache = new LRUCache<int, string>(4, 2);
        foreach (int i in Enumerable.Range(1, 4)) {
            cache.AddReplace(i, $"{i}");
        }
        Assert.That(cache.TryGet(1, out _), Is.True);
        cache.AddReplace(2, "two");

        cache.AddReplace(5, "5");

        Assert.That(cache.All().Keys, Is.EquivalentTo(new[] { 1, 2, 5 }));
        Assert.That(cache.TryGet(2, out string? second) ? second : null, Is.EqualTo("two"));
        Assert.That(cache.TryGet(3, out _), Is.False);
    }

    [Test]
    public void ManyThreadsKeepTheCacheWhole() {
        var cache = new LRUCache<int, int>(100, 5);

        Parallel.For(0, 40000, i => {
            int key = i * 7 % 150;
            if (cache.TryGet(key, out int value)) {
                Assert.That(value, Is.EqualTo(key));
            } else {
                cache.AddReplace(key, key);
            }
        });

        Assert.That(cache.Count(), Is.InRange(1, 100));
        Assert.That(cache.All(), Has.All.Matches<System.Collections.Generic.KeyValuePair<int, int>>(entry => entry.Key == entry.Value));
        cache.Clear();
        Assert.That(cache.Count(), Is.Zero);
        cache.AddReplace(1, 1);
        Assert.That(cache.TryGet(1, out _), Is.True);
    }
}
