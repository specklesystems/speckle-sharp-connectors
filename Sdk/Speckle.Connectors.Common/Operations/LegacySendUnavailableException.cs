using Speckle.Sdk;

namespace Speckle.Connectors.Common.Operations;

/// <summary>
/// The server has none of the ways a send without artefacts can end in a version: no packfile endpoints and no
/// <c>completeWithVersion</c> mutation.
/// </summary>
public sealed class LegacySendUnavailableException : SpeckleException
{
  public LegacySendUnavailableException()
    : base("This server no longer takes versions published this way.") { }

  public LegacySendUnavailableException(string? message)
    : base(message) { }

  public LegacySendUnavailableException(string? message, Exception? innerException)
    : base(message, innerException) { }
}
