using Genesis.Application;

namespace Genesis.Integration.Tests;

internal sealed class NoCompiler : IIntentCompiler
{
    public string Model => "unconfigured";
    public bool Configured => false;
    public Task<CompileResult> CompileAsync(CompileContext context, CancellationToken cancellation)
        => throw new InvalidOperationException("This test does not use remote commands.");
}
