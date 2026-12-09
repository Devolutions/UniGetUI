using UniGetUI.Core.IconEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.MicrosoftStoreManager.Internal;

namespace UniGetUI.PackageEngine.Managers.MicrosoftStoreManager;

internal sealed class MicrosoftStorePkgDetailsHelper : BasePkgDetailsHelper
{
    private readonly MicrosoftStore _store;

    public MicrosoftStorePkgDetailsHelper(MicrosoftStore manager)
        : base(manager)
    {
        _store = manager;
    }

    protected override void GetDetails_UnSafe(IPackageDetails details)
    {
        StoreProductDetails? parsed = Show(details.Package);
        if (parsed is not null)
            Apply(details, parsed);

        string? productId = StoreProductIds.IsProductId(parsed?.ProductId) ? parsed!.ProductId!.Trim() : null;
        if (productId is null && _store.TryGetProductId(details.Package, out string cachedProductId))
            productId = cachedProductId;

        if (productId is not null)
        {
            StoreCatalogRecord? catalog = _store.Catalog.Get(productId);
            if (catalog is not null)
            {
                ApplyCatalog(details, catalog, productId);
            }
            else
            {
                Uri storePage = BuildStorePageUri(productId);
                details.HomepageUrl ??= storePage;
                details.ManifestUrl ??= storePage;
            }
        }

        ApplyCachedFallbacks(details);
    }

    /// <summary>Runs <c>store show</c> for a package and records the identifiers it reports.</summary>
    private StoreProductDetails? Show(IPackage package)
    {
        StoreCommandResult result = _store.RunStore(
            LoggableTaskType.LoadPackageDetails,
            MicrosoftStore.InteractiveCommandTimeout,
            "show",
            _store.GetUpdateTarget(package)
        );
        if (!result.Succeeded)
            return null;

        StoreProductDetails? parsed = MicrosoftStoreOutput.ParseShow(result.Output);
        if (parsed is not null)
            CacheShowIdentifiers(package, parsed);
        return parsed;
    }

    internal static void Apply(IPackageDetails details, StoreProductDetails product)
    {
        details.Publisher = product.Publisher;
        details.Author = product.Developer ?? product.Publisher;

        if (product.Description is { Length: > 0 })
        {
            details.Description =
                product.AdditionalNotes is { Length: > 0 }
                && !product.Description.Contains(product.AdditionalNotes, StringComparison.OrdinalIgnoreCase)
                    ? $"{product.Description}\n\n{product.AdditionalNotes}"
                    : product.Description;
        }
        else if (product.AdditionalNotes is { Length: > 0 })
        {
            details.Description = product.AdditionalNotes;
        }

        if (product.Categories.Count > 0)
            details.Tags = [.. product.Categories];

        details.InstallerType = FormatInstallerType(product.Price);

        string? productId =
            StoreProductIds.IsProductId(product.ProductId) ? product.ProductId
            : StoreProductIds.IsProductId(details.Package.Id) ? details.Package.Id
            : null;

        if (productId is { Length: > 0 })
        {
            Uri storePage = BuildStorePageUri(productId);
            details.HomepageUrl = storePage;
            details.ManifestUrl = storePage;
        }
    }

    private void ApplyCatalog(IPackageDetails details, StoreCatalogRecord catalog, string productId)
    {
        string effectiveProductId = StoreProductIds.IsProductId(catalog.ProductId)
            ? catalog.ProductId
            : productId;

        if (string.IsNullOrWhiteSpace(details.Publisher) && catalog.Publisher is { Length: > 0 })
            details.Publisher = catalog.Publisher;

        if (string.IsNullOrWhiteSpace(details.Author))
        {
            string? author = catalog.Developer ?? catalog.Publisher;
            if (author is { Length: > 0 })
                details.Author = author;
        }

        if (string.IsNullOrWhiteSpace(details.Description) && catalog.Description is { Length: > 0 })
            details.Description = catalog.Description;

        if (catalog.InstallerSize > 0)
            details.InstallerSize = catalog.InstallerSize;

        if (string.IsNullOrWhiteSpace(details.UpdateDate) && catalog.UpdateDate is { Length: > 0 })
            details.UpdateDate = catalog.UpdateDate;

        if (catalog.ReleaseNotes is { Length: > 0 })
            details.ReleaseNotes = catalog.ReleaseNotes;

        Uri storePage = BuildStorePageUri(effectiveProductId);
        details.HomepageUrl = catalog.HomepageUrl ?? storePage;
        details.ManifestUrl = storePage;

        // The catalog only reports a package family name for MSIX products, which `store update`
        // takes in place of their Product ID.
        if (catalog.Pfn is { Length: > 0 })
        {
            if (!_store.HasUpdateTarget(details.Package.Id))
                _store.RememberUpdateTarget(details.Package.Id, catalog.Pfn);

            _store.Identities.RememberFamily(catalog.Pfn, effectiveProductId);
            _store.Identities.Save();
        }
    }

    private void CacheShowIdentifiers(IPackage package, StoreProductDetails parsed)
    {
        // Prefer the PFN for later `store update` / `store show` calls: it resolves without an
        // interactive disambiguation prompt, and `store update` refuses an MSIX Product ID.
        if (MicrosoftStoreCatalog.IsPackageFamilyName(parsed.Pfn))
            _store.RememberUpdateTarget(package.Id, parsed.Pfn!);

        // A display name is only tied to a Product ID when `store show` looked the app up by that
        // name, as `store update` would (an installed row without a Product ID). A Discover row
        // is looked up by its Product ID, and another product may share its name.
        string? shownName =
            !StoreProductIds.IsProductId(package.Id)
            && InstalledAppxIndex.NormalizeName(parsed.Name) == InstalledAppxIndex.NormalizeName(package.Name)
                ? parsed.Name
                : null;
        _store.Identities.RememberShownProduct(shownName, parsed.ProductId, parsed.Pfn);
        _store.Identities.Save();
    }

    /// <summary>
    /// The icon cache accepts no JPEG, and a game often has only JPEG box art (no PNG logo), so
    /// a Store CDN image is asked for as a 192px PNG, which the CDN converts and scales itself.
    /// </summary>
    internal static Uri AsPngIcon(Uri uri) =>
        uri.Host.Equals("store-images.s-microsoft.com", StringComparison.OrdinalIgnoreCase)
        && uri.Query.Length == 0
            ? new Uri(uri.AbsoluteUri + "?format=png&w=192&h=192")
            : uri;

    private static Uri BuildStorePageUri(string productId) =>
        new($"https://apps.microsoft.com/detail/{Uri.EscapeDataString(productId)}");

    private void ApplyCachedFallbacks(IPackageDetails details)
    {
        if (_store.TryGetInstalledMetadata(details.Package, out StoreInstalledItem? installed) && installed is not null)
        {
            if (string.IsNullOrWhiteSpace(details.Publisher) && installed.Publisher.Length > 0)
                details.Publisher = installed.Publisher;
            if (string.IsNullOrWhiteSpace(details.Author) && installed.Publisher.Length > 0)
                details.Author = installed.Publisher;
            if (string.IsNullOrWhiteSpace(details.UpdateDate) && installed.Date.Length > 0)
                details.UpdateDate = installed.Date;
        }

        if (_store.TryGetSearchMetadata(details.Package, out StoreSearchItem? search) && search is not null)
        {
            if (string.IsNullOrWhiteSpace(details.Publisher) && search.Publisher.Length > 0)
                details.Publisher = search.Publisher;
            if (string.IsNullOrWhiteSpace(details.Author) && search.Publisher.Length > 0)
                details.Author = search.Publisher;
            if (details.Tags.Length == 0 && search.Categories.Length > 0)
            {
                details.Tags = search.Categories.Split(
                    ',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                );
            }
            if (string.IsNullOrWhiteSpace(details.InstallerType))
                details.InstallerType = FormatInstallerType(search.Price);
        }

        if (string.IsNullOrWhiteSpace(details.InstallerType))
            details.InstallerType = CoreTools.Translate("Microsoft Store");

        if (details.HomepageUrl is null && StoreProductIds.IsProductId(details.Package.Id))
        {
            Uri storePage = BuildStorePageUri(details.Package.Id);
            details.HomepageUrl = storePage;
            details.ManifestUrl ??= storePage;
        }
    }

    private static string FormatInstallerType(string? price)
    {
        string baseLabel = CoreTools.Translate("Microsoft Store");
        if (string.IsNullOrWhiteSpace(price))
            return baseLabel;

        string trimmed = price.Trim();
        return trimmed.Equals("Free", StringComparison.OrdinalIgnoreCase)
            ? baseLabel
            : $"{baseLabel} ({trimmed})";
    }

    protected override CacheableIcon? GetIcon_UnSafe(IPackage package)
    {
        bool hasProductId = _store.TryGetProductId(package, out string productId);
        if (hasProductId && _store.Catalog.Get(productId)?.IconUri is { } uri)
            return new CacheableIcon(AsPngIcon(uri));

        // Without a Product ID, or with no catalog icon, an installed MSIX app's own logo is on
        // disk; find the package without running `store show` once per row.
        string? localLogo = FindInstalledLogo(package, hasProductId ? productId : null);
        return localLogo is null ? null : new CacheableIcon(localLogo);
    }

    private string? FindInstalledLogo(IPackage package, string? productId)
    {
        string? catalogPfn = productId is null ? null : _store.Catalog.Peek(productId)?.Pfn;
        string updateTarget = _store.GetUpdateTarget(package);

        InstalledAppxPackage? installed = _store.InstalledAppx.Find(
            [updateTarget, catalogPfn, package.Id],
            package.Name,
            package.VersionString
        );

        return installed is null ? null : _store.InstalledAppx.GetLogoPath(installed);
    }

    protected override IReadOnlyList<Uri> GetScreenshots_UnSafe(IPackage package)
    {
        if (!TryResolveProductIdForScreenshots(package, out string productId))
            return [];

        return _store.Catalog.Get(productId)?.Screenshots ?? [];
    }

    private bool TryResolveProductIdForScreenshots(IPackage package, out string productId)
    {
        if (_store.TryGetProductId(package, out productId))
            return true;

        if (_store.RunCommandOverride is null && !_store.IsReady())
        {
            productId = "";
            return false;
        }

        if (Show(package)?.ProductId is { } shown && StoreProductIds.IsProductId(shown))
        {
            productId = shown.Trim();
            return true;
        }

        productId = "";
        return false;
    }

    protected override string? GetInstallLocation_UnSafe(IPackage package) => null;

    protected override IReadOnlyList<string> GetInstallableVersions_UnSafe(IPackage package) =>
        throw new InvalidOperationException("Microsoft Store only installs the latest version of an app.");
}
