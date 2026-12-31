using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="SlotColorChains"/>: the uniforms compute the chain,
/// clamped stage by stage; the stages run; and the stamps name the values.</summary>
public class SlotColorChainsTests
{
    private static readonly float[] Identity = [.. ColorMatrixLayout.Identity];
    // Not symmetric, every entry distinct: a transposed or shifted layout shows.
    private static readonly float[] Some = [.. Enumerable.Range(1, ColorMatrixLayout.Length).Select(i => i / 32f)];
    private static readonly float[] Half = [.. Some.Select(v => v / 2)];

    private static (float[] Uniforms, int Stages, int Stamp) Set(SlotColorChains chains, SceneSlot slot, params float[] chain)
    {
        var uniforms = chains.Set(slot, chain, out int stages, out int stamp);
        return (uniforms.ToArray(), stages, stamp);
    }

    // What the shader computes: per stage mat4 (column-major) * c + offset, clamped.
    private static double[] Shader(float[] uniforms, int stages, double[] c)
    {
        for (int stage = 0; stage < stages; stage++)
        {
            var next = new double[4];
            for (int row = 0; row < 4; row++)
            {
                double v = uniforms[ColorMatrixLayout.MaxStages * 16 + stage * 4 + row];
                for (int col = 0; col < 4; col++) v += uniforms[stage * 16 + col * 4 + row] * c[col];
                next[row] = Math.Clamp(v, 0, 1);
            }
            c = next;
        }
        return c;
    }

    [Test]
    public async Task The_Uniforms_Are_The_Matrix_In_Columns_Then_Its_Offsets()
    {
        var (u, stages, _) = Set(new SlotColorChains(), SceneSlot.BaseCharts, Some);

        await Assert.That((u.Length, stages)).IsEqualTo((SlotColorChains.UniformLength, 1));
        for (int row = 0; row < 4; row++)
        {
            for (int col = 0; col < 4; col++) await Assert.That(u[col * 4 + row]).IsEqualTo(Some[row * 5 + col]);
            await Assert.That(u[ColorMatrixLayout.MaxStages * 16 + row]).IsEqualTo(Some[row * 5 + 4]);
        }
    }

    [Test]
    public async Task A_Chain_Clamps_After_Each_Stage_And_A_Short_One_Is_Padded_With_Identity_Stages()
    {
        // contrast(2) then brightness(0.5): CSS clamps white's 1.5 to 1 before
        // halving (0.5), where one folded matrix would give 0.75.
        float[] contrast2 = [2, 0, 0, 0, -0.5f, 0, 2, 0, 0, -0.5f, 0, 0, 2, 0, -0.5f, 0, 0, 0, 1, 0];
        float[] half = [0.5f, 0, 0, 0, 0, 0, 0.5f, 0, 0, 0, 0, 0, 0.5f, 0, 0, 0, 0, 0, 1, 0];

        var (u, stages, _) = Set(new SlotColorChains(), SceneSlot.BaseCharts, [.. contrast2, .. half]);

        await Assert.That(stages).IsEqualTo(2);
        await Assert.That(Shader(u, stages, [1, 1, 1, 1])).IsEquivalentTo(new double[] { 0.5, 0.5, 0.5, 1 }, CollectionOrdering.Matching);
        // The padding changes nothing.
        await Assert.That(Shader(u, ColorMatrixLayout.MaxStages, [1, 1, 1, 1]))
            .IsEquivalentTo(Shader(u, stages, [1, 1, 1, 1]), CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Chain_Of_Identity_Stages_Is_Off_And_An_Identity_Stage_Inside_A_Chain_Runs()
    {
        var chains = new SlotColorChains();

        var off = Set(chains, SceneSlot.BaseCharts, [.. Identity, .. Identity]);
        var inside = Set(chains, SceneSlot.Tracks, [.. Some, .. Identity, .. Identity, .. Some]);

        await Assert.That((off.Stages, off.Stamp)).IsEqualTo((0, 0));
        await Assert.That(inside.Stages).IsEqualTo(ColorMatrixLayout.MaxStages);
    }

    [Test]
    public async Task No_Slot_And_No_Whole_Chain_Are_Refused()
    {
        var chains = new SlotColorChains();

        await Assert.That(() => SlotColorChains.Validate((SceneSlot)SlotColorChains.SlotCount, Identity)).Throws<ArgumentException>();
        await Assert.That(() => Set(chains, SceneSlot.BaseCharts)).Throws<ArgumentException>();
        await Assert.That(() => Set(chains, SceneSlot.BaseCharts, new float[ColorMatrixLayout.MaxLength + ColorMatrixLayout.Length]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Slots_With_The_Same_Values_Share_A_Stamp_And_Other_Values_Get_A_New_One()
    {
        var chains = new SlotColorChains();
        int charts = Set(chains, SceneSlot.BaseCharts, Some).Stamp;

        await Assert.That(charts).IsNotEqualTo(0);
        // Padding with an identity is the same values.
        await Assert.That(Set(chains, SceneSlot.RadarSweep, [.. Some, .. Identity]).Stamp).IsEqualTo(charts);
        int half = Set(chains, SceneSlot.RadarSweep, Half).Stamp;
        await Assert.That(half).IsNotEqualTo(charts);
        // Chains that differ only in their last stage are other values.
        int longer = Set(chains, SceneSlot.Tracks, [.. Some, .. Identity, .. Identity, .. Half]).Stamp;
        await Assert.That(longer).IsNotEqualTo(charts);
        // The charts take the radar's values, and its stamp.
        await Assert.That(Set(chains, SceneSlot.BaseCharts, Half).Stamp).IsEqualTo(half);
        // Off, then on with values no slot holds: a stamp never used before.
        Set(chains, SceneSlot.BaseCharts, Identity);
        int again = Set(chains, SceneSlot.BaseCharts, Some).Stamp;
        await Assert.That(new[] { charts, half, longer }).DoesNotContain(again);
    }
}
