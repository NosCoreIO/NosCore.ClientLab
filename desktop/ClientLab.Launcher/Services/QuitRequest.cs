namespace NosCore.ClientLab.Launcher.Services;

/// <summary>
/// The last time the game was asked to quit. The game confirms with the player and does not say when they cancel, so a
/// request lapses: a later close asks again instead of dropping the game.
/// </summary>
public sealed class QuitRequest(TimeProvider clock)
{
    private static readonly TimeSpan Insisting = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Answering = TimeSpan.FromMinutes(1);
    private DateTimeOffset? asked;

    /// <summary>Closing again this soon means the player does not want to wait for the game.</summary>
    public bool Insisted => Within(Insisting);

    /// <summary>A game that quits this soon after the request does so because of it.</summary>
    public bool Answered => Within(Answering);

    public void Ask() => asked = clock.GetUtcNow();

    private bool Within(TimeSpan span) => asked is { } at && clock.GetUtcNow() - at < span;
}
