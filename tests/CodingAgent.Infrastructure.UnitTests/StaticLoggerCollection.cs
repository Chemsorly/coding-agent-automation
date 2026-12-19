using Xunit;

namespace CodingAgent.Infrastructure.UnitTests;

/// <summary>
/// Serializes test classes that mutate the global Serilog Log.Logger to prevent
/// race conditions when xUnit runs tests in parallel.
///
/// A shared collection only serializes the classes that opt in; tests in other collections still
/// run concurrently and log through the replaced global logger into the capturing sink. Running
/// this collection on its own prevents those warnings from leaking into its assertions.
/// </summary>
[CollectionDefinition("StaticLogger", DisableParallelization = true)]
public class StaticLoggerCollection;
