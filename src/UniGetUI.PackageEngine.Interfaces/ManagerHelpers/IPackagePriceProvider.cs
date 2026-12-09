namespace UniGetUI.PackageEngine.Interfaces.ManagerProviders;

/// <summary>
/// The list price of a package as its store shows it, for the Discover page's Price column.
/// </summary>
/// <param name="Text">What the column shows, already localized ("29,99 €", "Free").</param>
/// <param name="Amount">For sorting: 0 for a free package, null when no amount could be read.</param>
public sealed record PackagePrice(string Text, decimal? Amount);

/// <summary>
/// Implemented by a manager whose catalog sells packages. The Discover page shows a Price column
/// while at least one enabled manager implements it.
/// </summary>
public interface IPackagePriceProvider
{
    /// <summary>The list price of a package this manager returned, or null when it is not known.</summary>
    PackagePrice? GetListPrice(IPackage package);
}
