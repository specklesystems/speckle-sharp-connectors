using FluentAssertions;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Speckle.Connectors.DUI.Bridge;
using Speckle.Sdk.Credentials;

namespace Speckle.Connectors.DUI.Tests.Bridge;

public class TopLevelExceptionHandlerTests
{
  private sealed class RecordingLogger : ILogger<TopLevelExceptionHandler>
  {
    public List<LogLevel> Levels { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
      LogLevel logLevel,
      EventId eventId,
      TState state,
      Exception? exception,
      Func<TState, Exception?, string> formatter
    ) => Levels.Add(logLevel);
  }

  private static IEnumerable<TestCaseData> Cases()
  {
    yield return new TestCaseData(new OperationCanceledException(), LogLevel.Warning);
    yield return new TestCaseData(new AuthFlowException(), LogLevel.Warning);
    yield return new TestCaseData(new InvalidOperationException(), LogLevel.Error);
  }

  [TestCaseSource(nameof(Cases))]
  public void CatchUnhandled_LogsAtTheLevelOfTheException(Exception thrown, LogLevel expected)
  {
    var logger = new RecordingLogger();
    var sut = new TopLevelExceptionHandler(logger);

    var result = sut.CatchUnhandled(() => throw thrown);

    result.Exception.Should().BeSameAs(thrown);
    logger.Levels.Should().Equal(expected);
  }

  [Test]
  public async Task CatchUnhandledAsync_LogsACancellationAsAWarning()
  {
    var logger = new RecordingLogger();
    var sut = new TopLevelExceptionHandler(logger);
    var thrown = new OperationCanceledException();

    var result = await sut.CatchUnhandledAsync(() => Task.FromException(thrown));

    result.Exception.Should().BeSameAs(thrown);
    logger.Levels.Should().Equal(LogLevel.Warning);
  }

  [Test]
  public async Task CatchUnhandledAsync_LogsAnyOtherExceptionAsAnError()
  {
    var logger = new RecordingLogger();
    var sut = new TopLevelExceptionHandler(logger);

    await sut.CatchUnhandledAsync(() => Task.FromException(new InvalidOperationException()));

    logger.Levels.Should().Equal(LogLevel.Error);
  }
}
