namespace XXB.Core.Woodcutting;

public sealed record WoodOptions(int Rows = 999, int Columns = 0, int ChopInterval = 900,
    int TurnDelay = 200, int Horizontal = 700, int Vertical = 1000, int AfterBoundary = 300)
{
    public int PickupDelay { get; init; } = 1800;
    public int PickupHold { get; init; } = 800;

    public bool IsValid => Rows > 0 && Columns >= 0 && ChopInterval > 0 && TurnDelay >= 0 &&
        Horizontal > 0 && Vertical > 0 && AfterBoundary > 0 && PickupDelay >= 0 && PickupHold >= 0;
}

public enum WoodDirection { Forward, Left, Right }

public interface IWoodInput
{
    Task HoldAsync(WoodDirection direction, int milliseconds, CancellationToken cancellationToken);
    Task HoldPickupAsync(int milliseconds, CancellationToken cancellationToken);
    Task ClickAsync(CancellationToken cancellationToken);
    Task DelayAsync(int milliseconds, CancellationToken cancellationToken);
}

public static class WoodRoute
{
    public static async Task RunAsync(WoodOptions options, IWoodInput input, Action<int, int> progress,
        CancellationToken cancellationToken)
    {
        if (!options.IsValid || options.Columns == 0)
            throw new ArgumentException("A wood route needs valid settings and at least one column.", nameof(options));

        for (long row = 1; row <= options.Rows; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var direction = row % 2 == 1 ? WoodDirection.Right : WoodDirection.Left;
            if (row > 1)
            {
                await input.HoldAsync(WoodDirection.Forward, options.Vertical, cancellationToken);
                for (var tap = 0; tap < 3; tap++)
                {
                    await input.HoldAsync(direction, 50, cancellationToken);
                    await input.DelayAsync(45, cancellationToken);
                }
                await FaceTreeAsync();
            }

            for (long column = 1; column <= options.Columns; column++)
            {
                if (column > 1)
                {
                    await input.HoldAsync(direction, options.Horizontal, cancellationToken);
                    await FaceTreeAsync();
                }
                for (var hit = 0; hit < 3; hit++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await input.ClickAsync(cancellationToken);
                    await input.DelayAsync(hit < 2 ? options.ChopInterval : options.PickupDelay,
                        cancellationToken);
                }
                await input.HoldPickupAsync(options.PickupHold, cancellationToken);
                progress((int)row, (int)column);
            }

            if (row < options.Rows)
                await input.HoldAsync(direction, options.AfterBoundary, cancellationToken);
        }

        async Task FaceTreeAsync()
        {
            await input.HoldAsync(WoodDirection.Forward, 50, cancellationToken);
            await input.DelayAsync(options.TurnDelay, cancellationToken);
        }
    }
}
