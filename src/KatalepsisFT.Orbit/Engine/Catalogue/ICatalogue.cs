// Copied from Katalepsis Horizen.Ria/Engine/Catalogue/ICatalogue.cs at commit 9847e4f.
using KatalepsisFT.Orbit.Domain;

namespace KatalepsisFT.Orbit.Engine.Catalogue;

/// <summary>A platform model as shipped in the catalogue (seeded into RiaModels / RiaModelVersions).</summary>
public sealed record CatalogueModel(
    string Code,
    string Name,
    ModelKind Kind,
    string Description,
    ModelDefinition Definition,
    IReadOnlyList<string> Venues,
    bool RequiresDerivatives,
    bool RequiresOptions
);

public interface IModelCatalogue
{
    IReadOnlyList<CatalogueModel> GetModels();
}
