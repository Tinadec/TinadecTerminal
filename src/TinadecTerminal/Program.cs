using TinadecTerminal.Cli;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var router = new CommandRouter();
try
{
    return await router.ExecuteAsync(args, cts.Token).ConfigureAwait(false);
}
catch (OperationCanceledException)
{
    return 130;
}
catch (UnauthorizedAccessException ex)
{
    await Console.Error.WriteLineAsync($"Security policy violation: {ex.Message}").ConfigureAwait(false);
    return 3;
}
catch (Exception ex)
{
    await Console.Error.WriteLineAsync($"Fatal error: {ex.Message}").ConfigureAwait(false);
    return 1;
}
