using System.IO;
using NUnit.Framework;
using XXB.Desktop.Session;

[TestFixture]
public sealed class FishingModelCacheTests
{
    private static readonly FishingModelKey Key = new("fish.onnx", 1, DateTime.UnixEpoch, DateTime.UnixEpoch);

    [Test]
    public void HealthyIdleModelIsReusedAndDisposedOnceAtShutdown()
    {
        using var cache = new FishingModelCache<Model>(model => model.Healthy);
        var model = new Model();
        using (var first = cache.Rent(Key, () => model, out var reused))
            Assert.That(reused, Is.False);

        using (var next = cache.Rent(Key, UnexpectedLoad, out var reused))
        {
            Assert.That(reused, Is.True);
            Assert.That(next.Model, Is.SameAs(model));
        }
        Assert.That(model.DisposeCount, Is.Zero);
        cache.Dispose();
        Assert.That(model.DisposeCount, Is.EqualTo(1));
        Assert.Throws<ObjectDisposedException>(() => cache.Rent(Key, UnexpectedLoad, out _));
    }

    [Test]
    public void LateReturnCannotReplaceTheNextLease()
    {
        using var cache = new FishingModelCache<Model>(model => model.Healthy);
        var olderModel = new Model();
        using var older = cache.Rent(Key, () => olderModel, out _);
        var newModel = new Model();
        using (var newer = cache.Rent(Key, () => newModel, out var reused))
        {
            Assert.That(reused, Is.False);
            Assert.That(newer.Model, Is.Not.SameAs(older.Model));
        }
        older.Dispose();
        Assert.That(olderModel.DisposeCount, Is.EqualTo(1));
        using var next = cache.Rent(Key, UnexpectedLoad, out _);
        Assert.That(next.Model, Is.SameAs(newModel));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void InvalidatedOrClosedCacheDoesNotDisposeAnActiveModelUntilReturn(bool close)
    {
        using var cache = new FishingModelCache<Model>(model => model.Healthy);
        var model = new Model();
        using var lease = cache.Rent(Key, () => model, out _);
        if (close)
            cache.Dispose();
        else
            cache.Invalidate();
        Assert.That(model.DisposeCount, Is.Zero);
        lease.Dispose();
        Assert.That(model.DisposeCount, Is.EqualTo(1));
        if (!close)
        {
            using var next = cache.Rent(Key, () => new Model(), out var reused);
            Assert.That(reused, Is.False);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DeadWorkerIsNotReusedWhetherItFailsBeforeOrAfterReturn(bool failsWhileIdle)
    {
        using var cache = new FishingModelCache<Model>(model => model.Healthy);
        var model = new Model();
        using (var lease = cache.Rent(Key, () => model, out _))
            model.Healthy = failsWhileIdle;
        model.Healthy = false;

        using var next = cache.Rent(Key, () => new Model(), out var reused);
        Assert.That(reused, Is.False);
        Assert.That(model.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void SameNameWithModifiedModelIsReloadedAndFailedLoadCanBeRetried()
    {
        using var cache = new FishingModelCache<Model>(model => model.Healthy);
        var model = new Model();
        cache.Rent(Key, () => model, out _).Dispose();
        var changed = Key with { ModifiedUtc = Key.ModifiedUtc.AddSeconds(1) };
        Assert.Throws<IOException>(() => cache.Rent(changed, () => throw new IOException(), out _));
        Assert.That(model.DisposeCount, Is.EqualTo(1));
        using var next = cache.Rent(changed, () => new Model(), out var reused);
        Assert.That(reused, Is.False);
    }

    private static Model UnexpectedLoad() => throw new AssertionException("Expected a warm session.");

    private sealed class Model : IDisposable
    {
        internal bool Healthy { get; set; } = true;
        internal int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }
}
