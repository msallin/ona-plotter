using OnaPlotter.Engine;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GpuTexture"/>, the owner side of the created textures: the
/// GPU limit, one creation until a context loss, rows that cross only while
/// resident and only as asked, the radar's zero-copy row runs, the texture
/// gone with the context and made again (same id, every row re-sent) by its
/// owner's first frame after the restore, the free on dispose, and no
/// allocation on the per-frame path.
/// </summary>
public class GpuTextureTests
{
    private static (FakeGlBridge Bridge, MapEngineHealth Health) Make() => (new FakeGlBridge(), new MapEngineHealth());

    [Test]
    public async Task A_Side_Outside_One_To_The_Gpus_Limit_Is_Refused()
    {
        var (bridge, health) = Make();
        bridge.MaxTextureSizePx = 4096;

        await Assert.That(() => new GpuTexture(bridge, health, 4097, 16, TextureFormat.R8, TextureFilter.Nearest))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new GpuTexture(bridge, health, 16, 8192, TextureFormat.R8, TextureFilter.Nearest))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new GpuTexture(bridge, health, 0, 16, TextureFormat.R8, TextureFilter.Nearest))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new GpuTexture(bridge, health, 16, 16, (TextureFormat)7, TextureFilter.Nearest))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new GpuTexture(bridge, health, 16, 16, TextureFormat.R8, (TextureFilter)7))
            .Throws<ArgumentOutOfRangeException>();
        using var largest = new GpuTexture(bridge, health, 4096, 4096, TextureFormat.R8, TextureFilter.Nearest);
        await Assert.That(largest.EnsureCreated()).IsTrue();
    }

    [Test]
    public async Task It_Is_Made_Once_Clear_With_Its_Format_And_Filter()
    {
        var (bridge, health) = Make();
        using var texture = new GpuTexture(bridge, health, 8, 4, TextureFormat.Rgba8, TextureFilter.Linear);

        await Assert.That(texture.IsResident).IsFalse();
        await Assert.That(bridge.CreatedTextures).IsEmpty();
        await Assert.That(texture.EnsureCreated()).IsTrue();
        await Assert.That(texture.EnsureCreated()).IsFalse();

        var made = bridge.CreatedTextures[texture.Id];
        await Assert.That((made.Width, made.Height, made.Format, made.Filter))
            .IsEqualTo((8, 4, TextureFormat.Rgba8, TextureFilter.Linear));
        await Assert.That(made.Bytes.All(b => b == 0)).IsTrue();
        await Assert.That(bridge.TexturesMade).IsEqualTo(1);
        await Assert.That(texture.RowBytes).IsEqualTo(32);
        await Assert.That(bridge.Log.Count(e => e.StartsWith("createTexture", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    public async Task Ids_Are_Never_Shared()
    {
        var (bridge, health) = Make();
        using var a = new GpuTexture(bridge, health, 1, 1, TextureFormat.R8, TextureFilter.Nearest);
        using var b = new GpuTexture(bridge, health, 1, 1, TextureFormat.R8, TextureFilter.Nearest);
        await Assert.That(a.Id).IsNotEqualTo(b.Id);
        await Assert.That(a.Id).IsGreaterThanOrEqualTo(1);
        // A quad names it below the atlases' values: -2 - id.
        await Assert.That(a.QuadTexture).IsEqualTo(-2 - a.Id);
        await Assert.That(a.QuadTexture).IsLessThanOrEqualTo(QuadRecord.FirstCreatedTexture);
        await Assert.That(() => QuadRecord.CreatedTexture(0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Before_The_Mount_No_Texture_Is_Made_And_Says_So()
    {
        var (bridge, health) = Make();
        // glInterop answers 0 for a renderer that is not live.
        bridge.MaxTextureSizePx = 0;
        await Assert.That(() => new GpuTexture(bridge, health, 16, 16, TextureFormat.R8, TextureFilter.Nearest))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Rows_Cross_As_Given_Only_While_Resident()
    {
        var (bridge, health) = Make();
        using var texture = new GpuTexture(bridge, health, 3, 4, TextureFormat.R8, TextureFilter.Nearest);
        // Not made yet: nothing crosses (the owner uploads everything once made).
        texture.UpdateRows(0, 1, [1, 2, 3]);
        await Assert.That(bridge.CreatedTextures).IsEmpty();

        texture.EnsureCreated();
        texture.UpdateRows(1, 2, [1, 2, 3, 4, 5, 6]);
        texture.UpdateRows(0, 0, []);

        var made = bridge.CreatedTextures[texture.Id];
        await Assert.That(made.Bytes).IsEquivalentTo(new byte[] { 0, 0, 0, 1, 2, 3, 4, 5, 6, 0, 0, 0 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(made.Uploads).IsEquivalentTo([(1, 2)]);
    }

    [Test]
    public async Task Rows_Outside_The_Texture_Or_Of_The_Wrong_Length_Throw()
    {
        var (bridge, health) = Make();
        using var texture = new GpuTexture(bridge, health, 2, 4, TextureFormat.Rgba8, TextureFilter.Nearest);
        texture.EnsureCreated();

        await Assert.That(() => texture.UpdateRows(3, 2, new byte[16])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => texture.UpdateRows(-1, 1, new byte[8])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => texture.UpdateRows(0, -1, [])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => texture.UpdateRows(0, 1, new byte[7])).Throws<ArgumentException>();
        await Assert.That(bridge.CreatedTextures[texture.Id].UploadCount).IsEqualTo(0);
    }

    [Test]
    public async Task The_Radars_Dirty_Row_Runs_Upload_Straight_From_The_Picture()
    {
        // A12b's path: an R8 texture of spokes x cells, fed by the
        // picture's own row runs (ArraySegment views, no copy).
        var (bridge, health) = Make();
        var image = new RadarPolarImage(64, 32, false, null, false);
        var echo = new byte[32];
        Array.Fill(echo, (byte)200);
        await Assert.That(image.PaintSpoke(16, null, echo, 0, false, 0)).IsTrue();
        using var texture = new GpuTexture(bridge, health, image.CellsPerSpoke, image.Spokes, TextureFormat.R8, TextureFilter.Nearest);
        texture.EnsureCreated();

        while (image.TryTakeDirtyRun(out int first, out int count)) texture.UpdateRows(first, count, image.RowRun(first, count));

        await Assert.That(image.Row(16).ToArray().Any(b => b != 0)).IsTrue();
        await Assert.That(bridge.CreatedTextures[texture.Id].Bytes).IsEquivalentTo(image.Cells.ToArray(),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Lost_Context_Takes_It_And_The_Next_EnsureCreated_Makes_It_Again()
    {
        var (bridge, health) = Make();
        using var texture = new GpuTexture(bridge, health, 2, 2, TextureFormat.R8, TextureFilter.Nearest);
        texture.EnsureCreated();
        int id = texture.Id;

        health.RaiseContextLost();
        await Assert.That(texture.IsResident).IsFalse();
        texture.UpdateRows(0, 1, [9, 9]);
        await Assert.That(bridge.CreatedTextures[id].UploadCount).IsEqualTo(0);

        // While the renderer is still lost nothing is made, and it is tried again.
        bridge.LoseContext();
        await Assert.That(texture.EnsureCreated()).IsFalse();
        bridge.RestoreContext();
        await Assert.That(texture.EnsureCreated()).IsTrue();
        await Assert.That(texture.Id).IsEqualTo(id);
        await Assert.That(bridge.TexturesMade).IsEqualTo(2);
    }

    [Test]
    public async Task Dispose_Frees_What_The_Gpu_Holds_Once_And_Stops_Following_The_Context()
    {
        var (bridge, health) = Make();
        var texture = new GpuTexture(bridge, health, 2, 2, TextureFormat.R8, TextureFilter.Nearest);
        texture.EnsureCreated();

        texture.Dispose();
        texture.Dispose();
        health.RaiseContextLost();

        await Assert.That(bridge.FreedTextures).IsEquivalentTo([texture.Id]);
        await Assert.That(bridge.CreatedTextures).IsEmpty();
        await Assert.That(() => texture.EnsureCreated()).Throws<ObjectDisposedException>();

        // One gone with the context is not freed: the renderer holds none.
        var lost = new GpuTexture(bridge, health, 2, 2, TextureFormat.R8, TextureFilter.Nearest);
        lost.EnsureCreated();
        health.RaiseContextLost();
        lost.Dispose();
        await Assert.That(bridge.FreedTextures).IsEquivalentTo([texture.Id]);
    }

    [Test]
    public async Task The_Owners_Frame_Allocates_Nothing()
    {
        var (bridge, health) = Make();
        bridge.RecordLog = false;
        using var texture = new GpuTexture(bridge, health, 64, 64, TextureFormat.R8, TextureFilter.Nearest);
        var rows = new byte[4 * 64];
        var segment = new ArraySegment<byte>(rows, 0, rows.Length);
        texture.EnsureCreated();

        long bytes = Allocations.MinOf(() =>
        {
            if (!texture.EnsureCreated()) texture.UpdateRows(8, 4, segment);
        });

        await Assert.That(bytes).IsEqualTo(0L);
    }

    /// <summary>An owner as a lane writes one: a Layers stage that makes
    /// its texture when the GPU holds none and then uploads every row, and
    /// otherwise only the rows that changed.</summary>
    private sealed class Owner(GpuTexture texture, byte[] data) : IFrameStage
    {
        public int FullUploads { get; private set; }

        public void Run(double t)
        {
            if (!texture.EnsureCreated()) return;
            texture.UpdateRows(0, texture.Height, data);
            FullUploads++;
        }
    }

    [Test]
    public async Task Through_The_Host_The_Owner_Makes_It_Again_On_The_Restores_First_Frame()
    {
        var bridge = new FakeGlBridge();
        var health = new MapEngineHealth();
        var host = new GlEngineHost(bridge, health, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            new RecordingLogger<GpuTextureTests>(), 0, 20, gridPhaseMs: 0);
        host.Mount("map");
        byte[] data = [1, 2, 3, 4, 5, 6];
        using var texture = new GpuTexture(host.Bridge, host.Health, 3, 2, TextureFormat.R8, TextureFilter.Nearest);
        var owner = new Owner(texture, data);
        host.AddStage(FramePhase.Layers, owner);
        bridge.Frame();
        int id = texture.Id;
        await Assert.That(bridge.CreatedTextures[id].Bytes).IsEquivalentTo(data, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        bridge.LoseContext();
        await Assert.That(bridge.CreatedTextures).IsEmpty();
        await Assert.That(texture.IsResident).IsFalse();
        bridge.RestoreContext();
        bridge.Frame();

        await Assert.That(owner.FullUploads).IsEqualTo(2);
        await Assert.That(bridge.TexturesMade).IsEqualTo(2);
        await Assert.That(bridge.CreatedTextures[id].Bytes).IsEquivalentTo(data, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        host.Dispose();
    }
}
