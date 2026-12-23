using Speckle.Sdk;
using TSD.API.Remoting.Common;
using TSD.API.Remoting.Common.Properties;
using TSD.API.Remoting.Structure;
using TSD.API.Remoting.Structure.Design;

namespace Speckle.Converters.TSDShared.Results;

/// <summary>
/// One design result of a published element: the check (static, RSA, slab depth, …) and, for members and walls, the
/// span or panel it belongs to.
/// </summary>
public sealed record TsdDesignResultRow(
  string ObjectAppId,
  string Check,
  string? Position,
  string ResultType,
  string Component,
  double? Value,
  string? ValueText
);

public sealed class TsdDesignResultsExtractor
{
  public const string UTILIZATION = "utilization";
  public const string DESIGN_CHECK = "designCheck";

  private static readonly DesignType[] s_designTypes = { DesignType.Full, DesignType.Gravity, DesignType.Rsa };
  private static readonly DesignSubject[] s_designSubjects =
  {
    DesignSubject.All,
    DesignSubject.Steel,
    DesignSubject.Concrete,
  };

  private readonly ITsdModelDataProvider _applicationService;

  public TsdDesignResultsExtractor(ITsdModelDataProvider applicationService)
  {
    _applicationService = applicationService;
  }

  public async Task<List<TsdDesignResultRow>> ExtractAsync(
    IReadOnlySet<string> sentIds,
    CancellationToken cancellationToken
  )
  {
    var model = await _applicationService.GetModelAsync().ConfigureAwait(false);
    if (model is null)
    {
      throw new SpeckleException("Could not access the TSD model to extract design results.");
    }

    // check results of an obsolete design are still readable but no longer match the model, so they don't go out
    var condition = await model.GetDesignConditionAsync(cancellationToken).ConfigureAwait(false);
    if (condition is null || !IsDesignActual(condition))
    {
      throw new SpeckleException("The design hasn't run or is out of date. Run the design in TSD first.");
    }

    var rows = new List<TsdDesignResultRow>();

    foreach (var member in await model.GetMembersAsync(null, cancellationToken).ConfigureAwait(false) ?? [])
    {
      cancellationToken.ThrowIfCancellationRequested();
      string appId = member.Id.ToString();
      if (!sentIds.Contains(appId))
      {
        continue;
      }
      var spans =
        (await member.GetSpanAsync(null, cancellationToken).ConfigureAwait(false))?.ToList() ?? new List<IMemberSpan>();
      foreach (var span in spans)
      {
        string? position = spans.Count > 1 ? $"Span {span.Index + 1}" : null;
        AddCheckResults(rows, appId, position, () => span.CheckResults);
      }
    }

    foreach (var wall in await model.GetStructuralWallsAsync(null, cancellationToken).ConfigureAwait(false) ?? [])
    {
      cancellationToken.ThrowIfCancellationRequested();
      string appId = wall.Id.ToString();
      if (!sentIds.Contains(appId))
      {
        continue;
      }
      var panels =
        (await wall.GetSpanAsync(null, cancellationToken).ConfigureAwait(false))?.ToList()
        ?? new List<IStructuralWallPanel>();
      foreach (var panel in panels)
      {
        string? position = panels.Count > 1 ? $"Panel {panel.Index + 1}" : null;
        AddCheckResults(rows, appId, position, () => panel.CheckResults);
      }
    }

    foreach (var slabItem in await model.GetSlabItemsAsync(null, cancellationToken).ConfigureAwait(false) ?? [])
    {
      cancellationToken.ThrowIfCancellationRequested();
      string appId = slabItem.Id.ToString();
      if (!sentIds.Contains(appId))
      {
        continue;
      }
      AddCheckResult(rows, appId, "Overall", null, () => slabItem.CheckResult);
      AddCheckResult(rows, appId, "Bearing Pressure", null, () => slabItem.CheckResultBearingPressure);
      AddCheckResult(rows, appId, "Deflection", null, () => slabItem.CheckResultDeflection);
      AddCheckResult(rows, appId, "Slab Depth", null, () => slabItem.CheckResultSlabDepth);
      foreach (var (layer, result) in ReadDictionary(() => slabItem.CheckResultsByLayer))
      {
        AddCheckResult(rows, appId, $"Layer {layer}", null, () => result);
      }
    }

    return rows;
  }

  private static bool IsDesignActual(IDesignCondition condition)
  {
    foreach (var designType in s_designTypes)
    {
      foreach (var subject in s_designSubjects)
      {
        if (condition.GetStatus(designType, subject) == DesignStatus.Actual)
        {
          return true;
        }
      }
    }
    return false;
  }

  private static void AddCheckResults(
    List<TsdDesignResultRow> rows,
    string appId,
    string? position,
    Func<IDictionaryOfReadOnlyProperties<CheckResultType, ICheckResult>> read
  )
  {
    foreach (var (checkType, result) in ReadDictionary(read))
    {
      AddCheckResult(rows, appId, CheckName(checkType), position, () => result);
    }
  }

  private static void AddCheckResult(
    List<TsdDesignResultRow> rows,
    string appId,
    string check,
    string? position,
    Func<IReadOnlyProperty<ICheckResult>> read
  )
  {
    if (!TryGet(read, out var result) || result is null || !TryGet(() => result.CheckStatus, out var status))
    {
      return;
    }

    // not required / not applicable means TSD didn't check this, so there's no verdict to show
    if (status is CheckStatus.Unknown or CheckStatus.NotRequired or CheckStatus.NotApplicable)
    {
      return;
    }

    rows.Add(new TsdDesignResultRow(appId, check, position, DESIGN_CHECK, "status", null, status.ToString()));

    if (TryGet(() => result.UtilizationRatio, out var ratio) && double.IsFinite(ratio))
    {
      rows.Add(new TsdDesignResultRow(appId, check, position, UTILIZATION, "ratio", ratio, null));
    }
  }

  private static string CheckName(CheckResultType checkType) =>
    checkType switch
    {
      CheckResultType.Static => "Static",
      CheckResultType.Rsa => "RSA",
      CheckResultType.MemberStability => "Member Stability",
      _ => checkType.ToString(),
    };

  private static List<(TKey Key, IReadOnlyProperty<ICheckResult> Result)> ReadDictionary<TKey>(
    Func<IDictionaryOfReadOnlyProperties<TKey, ICheckResult>> read
  ) => TryGet(read, out var pairs) && pairs is not null ? pairs.Select(pair => (pair.Key, pair.Value)).ToList() : new();

  // a property that doesn't apply to this element (steel check on a concrete span, …) throws on read
  private static bool TryGet<T>(Func<IReadOnlyProperty<T>> read, out T value)
  {
    try
    {
      var property = read();
      if (property.IsApplicable)
      {
        value = property.Value;
        return true;
      }
    }
    catch (Exception ex) when (!ex.IsFatal())
    {
    }
    value = default!;
    return false;
  }
}
