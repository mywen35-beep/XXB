using System.IO;

namespace XXB.Desktop.Session;

internal readonly record struct FishingModelKey(string Path, long Length, DateTime ModifiedUtc, DateTime CreatedUtc)
{
    internal static FishingModelKey FromFile(string path)
    {
        var file = new FileInfo(path);
        return new(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }
}

internal sealed class FishingModelCache<T>(Func<T, bool> canReuse) : IDisposable where T : class, IDisposable
{
    private readonly object gate = new();
    private (FishingModelKey Key, T Model)? idle;
    private long generation;
    private bool disposed;

    internal Lease Rent(FishingModelKey key, Func<T> load, out bool reused)
    {
        (FishingModelKey Key, T Model)? previous;
        long ticket;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            previous = idle;
            idle = null;
            ticket = ++generation;
        }

        reused = previous is { } entry && entry.Key == key && canReuse(entry.Model);
        if (!reused)
            previous?.Model.Dispose();
        var model = reused ? previous!.Value.Model : load();
        return new(model, value => Return(key, ticket, value));
    }

    private void Return(FishingModelKey key, long ticket, T model)
    {
        lock (gate)
        {
            // An older run may still be finishing after a stop or a settings change.
            if (!disposed && ticket == generation && canReuse(model))
            {
                idle = (key, model);
                return;
            }
        }
        model.Dispose();
    }

    internal void Invalidate() => Clear(close: false);

    public void Dispose() => Clear(close: true);

    private void Clear(bool close)
    {
        T? release;
        lock (gate)
        {
            if (close)
                disposed = true;
            generation++;
            release = idle?.Model;
            idle = null;
        }
        release?.Dispose();
    }

    internal sealed class Lease(T model, Action<T>? returnModel = null) : IDisposable
    {
        private T? owned = model;

        internal T Model => owned ?? throw new ObjectDisposedException(nameof(Lease));

        public void Dispose()
        {
            if (Interlocked.Exchange(ref owned, null) is not { } value)
                return;
            if (returnModel is null)
                value.Dispose();
            else
                returnModel(value);
        }
    }
}
