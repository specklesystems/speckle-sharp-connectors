using Autodesk.Revit.DB;

namespace Speckle.Connectors.Revit.HostApp;

public class DesignOptionsHandler
{
  // Document-wide and view-independent: a view publish that asks for every option still leaves
  // annotations in the views that own them (ENG-10901). categoryLimit keeps a category publish
  // inside the categories on the card; a view publish passes null.
  public IReadOnlyList<Element> CollectDesignOptionElements(Document document, ElementFilter? categoryLimit = null)
  {
    using var optionCollector = new FilteredElementCollector(document);
    var optionIds = optionCollector.OfClass(typeof(DesignOption)).ToElementIds();

    var collected = new List<Element>();
    foreach (ElementId optionId in optionIds)
    {
      using var optionFilter = new ElementDesignOptionFilter(optionId);
      using var collector = new FilteredElementCollector(document);
      collector.WhereElementIsNotElementType().WhereElementIsViewIndependent().WherePasses(optionFilter);
      if (categoryLimit is not null)
      {
        collector.WherePasses(categoryLimit);
      }

      collected.AddRange(collector);
    }

    return collected;
  }
}
