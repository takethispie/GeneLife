using Genelife.Messages.Events;

namespace Genelife.Components.Gen;

/// <summary>
/// Turns a genos's <see cref="Traits"/> component into the payload the two creation facts state
/// (<c>GenosCreated</c> and <c>BirthRecorded</c>), so the five sites that generate traits cannot each
/// invent a field order (P1c, <c>docs/plans/event-sourced-world-state.md</c> §5).
/// </summary>
public static class TraitsPayload
{
    public static GenosTraits From(Traits traits, int appearanceVersion = 1) =>
        new(
            (int)traits.Sex,
            (int)traits.Temperament,
            (int)traits.Aptitude,
            (int)traits.Morphotype,
            (int)traits.Handedness,
            (int)traits.HeightPotential,
            (int)traits.EyeColor,
            (int)traits.HairColor,
            (int)traits.SkinTone,
            (int)traits.FaceShape,
            appearanceVersion);
}
