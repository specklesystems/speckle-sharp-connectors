using Autodesk.Revit.DB;

namespace Speckle.Connectors.Revit.HostApp;

/// <summary>
/// Collects elements that belong to a design option. The caller decides whether to append them
/// and drops ids it already has.
/// </summary>
public class DesignOptionsHandler
{
  // Document-wide and view-independent: a view publish that asks for every option still leaves
  // annotations in the views that own them (ENG-10901).
  public IReadOnlyList<Element> CollectDesignOptionElements(Document document)
  {
    using var optionCollector = new FilteredElementCollector(document);
    var optionIds = optionCollector.OfClass(typeof(DesignOption)).ToElementIds();

    var collected = new List<Element>();
    foreach (ElementId optionId in optionIds)
    {
      using var optionFilter = new ElementDesignOptionFilter(optionId);
      using var collector = new FilteredElementCollector(document);
      collected.AddRange(
        collector.WhereElementIsNotElementType().WhereElementIsViewIndependent().WherePasses(optionFilter)
      );
    }

    return collected;
  }
}
