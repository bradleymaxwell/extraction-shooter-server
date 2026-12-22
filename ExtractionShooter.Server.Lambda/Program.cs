using Amazon.Lambda.RuntimeSupport;
using ExtractionShooter.Server.Lambda.DatabaseSetup;

// Every Lambda function runs this same program; the function's Handler setting (which Lambda passes as _HANDLER) picks
// what it does. To add one: write its handler, add it here, and create the function with that name in its CDK stack.
var name = Environment.GetEnvironmentVariable("_HANDLER");
Func<Stream, Task> handler = name switch
{
    nameof(DatabaseSetupHandler) => DatabaseSetupHandler.HandleAsync,
    _ => throw new InvalidOperationException($"No handler named '{name}'")
};

using var bootstrap = new LambdaBootstrap(HandlerWrapper.GetHandlerWrapper(handler));
await bootstrap.RunAsync();
