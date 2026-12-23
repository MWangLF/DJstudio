using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

// The player and mini window share one texture. Only the UI thread changes its owner.
internal sealed class AlbumCover(TrackSources sources, ITextureProvider textures, CancellationToken lifetime)
{
    private (Track? Online, string? File) current;
    private CancellationTokenSource? cancellation;
    private Task<(IDalamudTextureWrap? Texture, IDalamudTextureWrap? Blurred, Vector4? Ambient)>? loading;
    private IDalamudTextureWrap? texture;
    private IDalamudTextureWrap? blurredBackdrop;
    private Vector4? ambientColor;
    internal ITextureProvider Textures => textures;
    public IDalamudTextureWrap? Texture => texture;
    public IDalamudTextureWrap? BlurredBackdrop => blurredBackdrop;
    public Vector4? AmbientColor => ambientColor;

    public void Draw(Track? track, string? file, float size, bool lyricToggleHint = false)
    {
        var key = track?.Online != null ? (track, (string?)null) : ((Track?)null, track?.Id ?? file);
        if (current != key)
        {
            Reset();
            current = key;
            if (key != default)
            {
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                var token = cancellation.Token;
                loading = Task.Run(() => Load(key.Item1, key.Item2, token));
            }
        }
        if (loading is { IsCompleted: true } done)
        {
            loading = null;
            (texture, blurredBackdrop, ambientColor) = done.GetAwaiter().GetResult();
        }
        var p = ImGui.GetCursorScreenPos();
        DrawTo(ImGui.GetWindowDrawList(), p, size);
        ImGui.Dummy(new Vector2(size));
        if (!ImGui.IsItemHovered()) return;
        if (current == default)
        {
            if (lyricToggleHint) Hint(T("cover.toggle_hint"));
            return;
        }
        BeginHint();
        if (texture != null)
        {
            var scale = 200 * G / Math.Max(texture.Width, texture.Height);
            ImGui.Image(texture.Handle, new Vector2(texture.Width, texture.Height) * scale);
        }
        else ImGui.TextUnformatted(T(loading == null ? "cover.none" : "cover.loading"));
        ImGui.TextDisabled(T(lyricToggleHint ? "cover.help_toggle" : "cover.help_reload"));
        EndHint();
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Right)) Reset();
    }

    public void DrawTo(ImDrawListPtr draw, Vector2 pos, float size)
    {
        var end = pos + new Vector2(size);
        if (texture is { } image)
        {
            var crop = new Vector2(Math.Min(image.Width, image.Height)) / new Vector2(image.Width, image.Height);
            draw.AddImageRounded(image.Handle, pos, end, (Vector2.One - crop) / 2, (Vector2.One + crop) / 2,
                ImGui.GetColorU32(Vector4.One), CardRadius);
            draw.AddRect(pos, end, ImGui.GetColorU32(Edge), CardRadius);
        }
        else
        {
            DrawPanel(draw, pos, end, Tint);
            Bars(draw, (pos + end) / 2, 1.3f);
        }
    }

    private async Task<(IDalamudTextureWrap? Texture, IDalamudTextureWrap? Blurred, Vector4? Ambient)> Load(Track? online, string? path, CancellationToken token)
    {
        IDalamudTextureWrap? tex = null;
        IDalamudTextureWrap? blurredTex = null;
        try
        {
            await Task.Delay(180, token).ConfigureAwait(false);
            var bytes = online != null
                ? await sources.GetOnlineCoverAsync(online, token).ConfigureAwait(false)
                : CoverArt.ReadLocal(path!, token);
            if (bytes == null || !CoverArt.IsSupported(bytes)) return default;
            token.ThrowIfCancellationRequested();
            var (ambient, blurredRgba, blurSize) = CoverColorSampler.SampleAndBlur(bytes, blurSize: 96);
            tex = await textures.CreateFromImageAsync(bytes, "DJstudio Cover", token).ConfigureAwait(false);
            if (blurredRgba != null && blurSize > 0)
            {
                token.ThrowIfCancellationRequested();
                blurredTex = await textures.CreateFromRawAsync(
                    RawImageSpecification.Rgba32(blurSize, blurSize), blurredRgba, "DJstudio Blurred Cover", token).ConfigureAwait(false);
            }
            return (tex, blurredTex, ambient);
        }
        catch (Exception)
        {
            tex?.Dispose();
            blurredTex?.Dispose();
            return default;
        } // A bad picture must never interrupt playback or window drawing.
    }

    public void Reset()
    {
        current = default;
        cancellation?.Cancel();
        cancellation?.Dispose();
        cancellation = null;
        texture?.Dispose();
        texture = null;
        blurredBackdrop?.Dispose();
        blurredBackdrop = null;
        ambientColor = null;
        // A texture upload can finish after cancellation. Dispose that result, never display it.
        if (loading != null)
            _ = loading.ContinueWith(t =>
                {
                    t.Result.Texture?.Dispose();
                    t.Result.Blurred?.Dispose();
                }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        loading = null;
    }
}
