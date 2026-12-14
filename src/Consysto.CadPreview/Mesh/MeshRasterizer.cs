using System.Numerics;

namespace Consysto.CadPreview.Mesh;

/// <summary>Premultiplied BGRA pixels, top row first.</summary>
public sealed class RasterImage(int width, int height, byte[] pixels)
{
    public int Width { get; } = width;

    public int Height { get; } = height;

    public byte[] Pixels { get; } = pixels;
}

/// <summary>Orbit camera around the model: angles in degrees, zoom relative to the fitted size, pan in output pixels.</summary>
public readonly record struct MeshView(float AzimuthDegrees, float ElevationDegrees, float Zoom, float PanX, float PanY)
{
    /// <summary>Three-quarter view from front-right-above, the way CAD home views show a part.</summary>
    public static MeshView Home => new(35, 28, 1, 0, 0);
}

public enum MeshFit
{
    /// <summary>Frames the projected vertices of this particular view: the fullest picture, for thumbnails.</summary>
    Tight,

    /// <summary>Frames the bounding sphere: the model keeps its size while it rotates, for interactive views.</summary>
    Sphere,
}

public enum MeshRenderMode
{
    Shaded,
    ShadedWithEdges,
    Arctic,
    Technical,
    XRay,
    Wireframe,
}

/// <summary>
/// Software renderer for meshes: orthographic view, flat shading, z-buffer, optional supersampling, transparent
/// background. Needs no GPU device and no visual tree, so it works on any thread and under Native AOT.
/// An instance keeps its buffers between frames; the static helper is for one-off thumbnails.
/// </summary>
public sealed class MeshRasterizer
{
    private const int MaximumSamplePixels = 4 * 1024 * 1024;

    // The same neutral steel for thumbnails and the interactive view.
    private static readonly Vector3 BaseColor = new(0.62f, 0.66f, 0.70f);

    private float[] depth = [];
    private byte[] shade = [];
    private Vector3[] sampleNormals = [];
    private byte[] pixels = [];

    public static RasterImage RenderThumbnail(Mesh3D mesh, int width, int height, MeshRenderMode mode = MeshRenderMode.Shaded)
    {
        var image = new MeshRasterizer().RenderFrame(mesh, width, height, MeshView.Home, MeshFit.Tight, supersample: 2, mode);
        return new RasterImage(image.Width, image.Height, image.Pixels);
    }

    /// <summary>
    /// Output pixels per requested pixel in the last frame: below 1 when the frame was too large for the sample budget.
    /// The host scales the frame back by this factor, the same on both sides.
    /// </summary>
    public double LastResolution { get; private set; } = 1;

    /// <returns>An image over this instance's buffer: valid until the next frame.</returns>
    public RasterImage RenderFrame(Mesh3D mesh, int width, int height, MeshView view, MeshFit fit, int supersample, MeshRenderMode mode = MeshRenderMode.Shaded)
    {
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);
        supersample = Math.Clamp(supersample, 1, 4);

        // Limit retained buffers even when a high-DPI preview fills a large display.
        int maximumOutputPixels = MaximumSamplePixels / (supersample * supersample);
        double resolution = Math.Min(1, Math.Min(
            Math.Sqrt(maximumOutputPixels / ((double)width * height)),
            maximumOutputPixels / (double)Math.Max(width, height)));
        width = Math.Max(1, (int)(width * resolution));
        height = Math.Max(1, (int)(height * resolution));
        LastResolution = resolution;
        view = view with { PanX = view.PanX * (float)resolution, PanY = view.PanY * (float)resolution };
        int sampleWidth = width * supersample;
        int sampleHeight = height * supersample;

        EnsureBuffers(sampleWidth * sampleHeight, width * height * 4, mode != MeshRenderMode.Shaded);
        Array.Fill(depth, float.NegativeInfinity, 0, sampleWidth * sampleHeight);
        Array.Clear(pixels, 0, width * height * 4);
        var image = new RasterImage(width, height, pixels);
        if (mesh.IsEmpty)
            return image;

        var projection = MeshProjection.Create(mesh, sampleWidth, sampleHeight, view, fit, supersample);
        var (right, up, toward) = (projection.Right, projection.Up, projection.Toward);

        // Lights are fixed to the camera: a key light from the upper left and a weak fill from the right.
        var key = Vector3.Normalize(new Vector3(-0.35f, 0.55f, 0.75f));
        var fill = Vector3.Normalize(new Vector3(0.6f, -0.1f, 0.8f));
        bool storeNormals = mode != MeshRenderMode.Shaded;

        var vertices = mesh.Vertices;
        for (int i = 0; i + 2 < vertices.Length; i += 3)
        {
            var a = vertices[i];
            var b = vertices[i + 1];
            var c = vertices[i + 2];
            var normal = Vector3.Cross(b - a, c - a);
            float length = normal.Length();
            if (length <= 0 || !float.IsFinite(length))
                continue;
            normal /= length;

            // Open meshes show their inside: light both sides of a face alike.
            var viewNormal = new Vector3(Vector3.Dot(normal, right), Vector3.Dot(normal, up), Vector3.Dot(normal, toward));
            if (viewNormal.Z < 0)
                viewNormal = -viewNormal;
            float intensity = 0.28f + 0.62f * Math.Max(0, Vector3.Dot(viewNormal, key)) + 0.18f * Math.Max(0, Vector3.Dot(viewNormal, fill));
            byte faceShade = (byte)Math.Clamp(intensity * 255, 0, 255);

            RasterizeTriangle(projection.Project(a), projection.Project(b), projection.Project(c), faceShade, viewNormal, storeNormals, sampleWidth, sampleHeight);
        }

        Resolve(width, height, sampleWidth, sampleHeight, supersample, mesh.Radius, mode);
        return image;
    }

    private void EnsureBuffers(int samples, int pixelBytes, bool needNormals)
    {
        if (depth.Length < samples)
        {
            depth = new float[samples];
            shade = new byte[samples];
        }

        if (needNormals && sampleNormals.Length < samples)
            sampleNormals = new Vector3[samples];

        if (pixels.Length != pixelBytes)
            pixels = new byte[pixelBytes];
    }

    // Screen coordinates in samples; Z grows towards the viewer.
    private void RasterizeTriangle(Vector3 p0, Vector3 p1, Vector3 p2, byte faceShade, Vector3 viewNormal, bool storeNormal, int width, int height)
    {
        float area = Edge(p0, p1, p2.X, p2.Y);
        if (MathF.Abs(area) < 1e-9f)
            return;

        int minX = Math.Max(0, (int)MathF.Floor(Math.Min(p0.X, Math.Min(p1.X, p2.X))));
        int maxX = Math.Min(width - 1, (int)MathF.Ceiling(Math.Max(p0.X, Math.Max(p1.X, p2.X))));
        int minY = Math.Max(0, (int)MathF.Floor(Math.Min(p0.Y, Math.Min(p1.Y, p2.Y))));
        int maxY = Math.Min(height - 1, (int)MathF.Ceiling(Math.Max(p0.Y, Math.Max(p1.Y, p2.Y))));
        if (minX > maxX || minY > maxY)
            return;

        float inverseArea = 1f / area;
        var depth = this.depth;
        var shade = this.shade;

        for (int y = minY; y <= maxY; y++)
        {
            float sampleY = y + 0.5f;
            int row = y * width;

            // Long thin triangles (big flat faces of large parts) cover a sliver of their bounding box:
            // narrow each row to the span where all three edge functions keep the area's sign.
            float spanStart = minX, spanEnd = maxX + 1;
            if (!ClipSpan(p1, p2, sampleY, inverseArea, ref spanStart, ref spanEnd)
                || !ClipSpan(p2, p0, sampleY, inverseArea, ref spanStart, ref spanEnd)
                || !ClipSpan(p0, p1, sampleY, inverseArea, ref spanStart, ref spanEnd))
                continue;

            int firstX = Math.Max(minX, (int)MathF.Floor(spanStart - 0.5f));
            int lastX = Math.Min(maxX, (int)MathF.Ceiling(spanEnd - 0.5f));
            for (int x = firstX; x <= lastX; x++)
            {
                float sampleX = x + 0.5f;
                // Barycentric weights; all share the sign of the area when the sample is inside, whatever the winding.
                float w0 = Edge(p1, p2, sampleX, sampleY) * inverseArea;
                float w1 = Edge(p2, p0, sampleX, sampleY) * inverseArea;
                float w2 = Edge(p0, p1, sampleX, sampleY) * inverseArea;
                if (w0 < 0 || w1 < 0 || w2 < 0)
                    continue;

                float z = w0 * p0.Z + w1 * p1.Z + w2 * p2.Z;
                int index = row + x;
                if (z <= depth[index])
                    continue;

                depth[index] = z;
                shade[index] = faceShade;
                if (storeNormal)
                    sampleNormals[index] = viewNormal;
            }
        }
    }

    private static float Edge(Vector3 a, Vector3 b, float x, float y) => (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);

    // Edge(a, b, x, y) * inverseArea is linear in x: slope * x + intercept. Keeps [start, end] where it is not negative.
    // The bounds are only a shortcut with a sample of slack; the per-sample weight test still decides.
    private static bool ClipSpan(Vector3 a, Vector3 b, float y, float inverseArea, ref float start, ref float end)
    {
        float slope = (a.Y - b.Y) * inverseArea;
        float intercept = ((b.X - a.X) * (y - a.Y) + (b.Y - a.Y) * a.X) * inverseArea;
        if (MathF.Abs(slope) < 1e-12f)
            return intercept >= -1e-6f;

        float crossing = -intercept / slope;
        if (slope > 0)
            start = Math.Max(start, crossing - 1);
        else
            end = Math.Min(end, crossing + 1);
        return start <= end;
    }

    // Averages each supersample block; uncovered samples count as transparent, which anti-aliases the silhouette.
    private void Resolve(int width, int height, int sampleWidth, int sampleHeight, int supersample, float modelRadius, MeshRenderMode mode)
    {
        int samples = supersample * supersample;
        if (mode == MeshRenderMode.Shaded)
        {
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int covered = 0;
                    int shadeSum = 0;
                    for (int sy = 0; sy < supersample; sy++)
                    {
                        int row = (y * supersample + sy) * sampleWidth;
                        for (int sx = 0; sx < supersample; sx++)
                        {
                            int index = row + x * supersample + sx;
                            if (float.IsNegativeInfinity(depth[index]))
                                continue;
                            covered++;
                            shadeSum += shade[index];
                        }
                    }

                    if (covered == 0)
                        continue;

                    int pixel = (y * width + x) * 4;
                    float light = shadeSum / (float)samples;
                    pixels[pixel] = (byte)(BaseColor.Z * light);
                    pixels[pixel + 1] = (byte)(BaseColor.Y * light);
                    pixels[pixel + 2] = (byte)(BaseColor.X * light);
                    pixels[pixel + 3] = (byte)(covered * 255 / samples);
                }
            }
            return;
        }

        float depthJump = Math.Max(modelRadius * 0.025f, 1e-4f);
        int aoStep = Math.Max(2, supersample * 2);
        float aoScale = Math.Max(modelRadius * 0.12f, 1e-3f);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int covered = 0;
                int edgeHits = 0;
                int shadeSum = 0;
                float aoSum = 0f;

                for (int sy = 0; sy < supersample; sy++)
                {
                    int iy = y * supersample + sy;
                    int row = iy * sampleWidth;
                    for (int sx = 0; sx < supersample; sx++)
                    {
                        int ix = x * supersample + sx;
                        int index = row + ix;
                        float z = depth[index];
                        if (float.IsNegativeInfinity(z))
                            continue;

                        covered++;
                        shadeSum += shade[index];

                        if (mode is MeshRenderMode.ShadedWithEdges or MeshRenderMode.Technical or MeshRenderMode.XRay or MeshRenderMode.Wireframe)
                        {
                            if (IsFeatureEdge(ix, iy, z, sampleNormals[index], sampleWidth, sampleHeight, depthJump))
                                edgeHits++;
                        }

                        if (mode == MeshRenderMode.Arctic)
                            aoSum += ComputeSampleAo(ix, iy, z, sampleWidth, sampleHeight, aoStep, aoScale);
                    }
                }

                if (covered == 0)
                    continue;

                int pixel = (y * width + x) * 4;
                float covFrac = covered / (float)samples;
                float edgeFrac = edgeHits / (float)covered;

                switch (mode)
                {
                    case MeshRenderMode.ShadedWithEdges:
                    {
                        float light = shadeSum / (float)covered;
                        float r = BaseColor.X * light;
                        float g = BaseColor.Y * light;
                        float b = BaseColor.Z * light;
                        float k = 1f - edgeFrac * 0.85f;
                        byte a = (byte)(covFrac * 255);
                        pixels[pixel] = (byte)(b * k * covFrac);
                        pixels[pixel + 1] = (byte)(g * k * covFrac);
                        pixels[pixel + 2] = (byte)(r * k * covFrac);
                        pixels[pixel + 3] = a;
                        break;
                    }
                    case MeshRenderMode.Arctic:
                    {
                        float ao = Math.Clamp(aoSum / covered, 0.25f, 1f);
                        float light = (0.72f + 0.28f * (shadeSum / (255f * covered))) * ao;
                        byte val = (byte)Math.Clamp(light * 246f * covFrac, 0, 255);
                        pixels[pixel] = val;
                        pixels[pixel + 1] = val;
                        pixels[pixel + 2] = val;
                        pixels[pixel + 3] = (byte)(covFrac * 255);
                        break;
                    }
                    case MeshRenderMode.Technical:
                    {
                        // White paper fill with crisp dark CAD edges
                        float fillVal = 248f * (1f - edgeFrac * 0.90f);
                        byte val = (byte)Math.Clamp(fillVal * covFrac, 0, 255);
                        pixels[pixel] = val;
                        pixels[pixel + 1] = val;
                        pixels[pixel + 2] = val;
                        pixels[pixel + 3] = (byte)(covFrac * 255);
                        break;
                    }
                    case MeshRenderMode.XRay:
                    {
                        float alpha = Math.Clamp(0.32f + edgeFrac * 0.62f, 0f, 1f) * covFrac;
                        float light = shadeSum / (float)covered;
                        float k = 1f - edgeFrac * 0.85f;
                        pixels[pixel] = (byte)Math.Clamp(BaseColor.Z * light * k * alpha, 0, 255);
                        pixels[pixel + 1] = (byte)Math.Clamp(BaseColor.Y * light * k * alpha, 0, 255);
                        pixels[pixel + 2] = (byte)Math.Clamp(BaseColor.X * light * k * alpha, 0, 255);
                        pixels[pixel + 3] = (byte)(alpha * 255);
                        break;
                    }
                    case MeshRenderMode.Wireframe:
                    {
                        if (edgeHits == 0)
                            break;
                        byte a = (byte)Math.Clamp(edgeFrac * covFrac * 255f, 0, 255);
                        byte c = (byte)(36 * a / 255);
                        pixels[pixel] = c;
                        pixels[pixel + 1] = c;
                        pixels[pixel + 2] = c;
                        pixels[pixel + 3] = a;
                        break;
                    }
                }
            }
        }
    }

    private bool IsFeatureEdge(int x, int y, float z, Vector3 n, int width, int height, float depthJump)
    {
        if (x + 1 >= width || y + 1 >= height || x == 0 || y == 0)
            return true;

        int rightIdx = y * width + (x + 1);
        int downIdx = (y + 1) * width + x;
        float zr = depth[rightIdx];
        float zd = depth[downIdx];

        if (float.IsNegativeInfinity(zr) || float.IsNegativeInfinity(zd))
            return true;
        if (MathF.Abs(z - zr) > depthJump || MathF.Abs(z - zd) > depthJump)
            return true;

        return Vector3.Dot(n, sampleNormals[rightIdx]) < 0.90f
            || Vector3.Dot(n, sampleNormals[downIdx]) < 0.90f;
    }

    private float ComputeSampleAo(int x, int y, float z, int width, int height, int step, float aoScale)
    {
        float occ = 0f;
        ReadOnlySpan<(int Dx, int Dy)> dirs =
        [
            (1, 0), (-1, 0), (0, 1), (0, -1),
            (1, 1), (-1, 1), (1, -1), (-1, -1),
        ];

        foreach (var (dx, dy) in dirs)
        {
            int nx = x + dx * step;
            int ny = y + dy * step;
            if ((uint)nx >= (uint)width || (uint)ny >= (uint)height)
                continue;

            float nz = depth[ny * width + nx];
            if (float.IsNegativeInfinity(nz))
                continue;

            float dz = nz - z;
            if (dz > 1e-4f && dz < aoScale)
                occ += dz / aoScale;
        }

        return 1f - Math.Min(0.70f, occ * 0.22f);
    }
}

/// <summary>
/// Where the orthographic camera of a frame puts the model: screen X to the right and Y down in output units (pixels
/// or DIPs), Z towards the viewer in model units. Overlays and picking use the same mapping the rasterizer draws with.
/// </summary>
public sealed class MeshProjection
{
    private const float MarginFraction = 0.06f;

    private MeshProjection(Vector3 right, Vector3 up, Vector3 toward, float scale, float offsetX, float offsetY)
    {
        Right = right;
        Up = up;
        Toward = toward;
        Scale = scale;
        OffsetX = offsetX;
        OffsetY = offsetY;
    }

    public Vector3 Right { get; }

    public Vector3 Up { get; }

    public Vector3 Toward { get; }

    /// <summary>Output units per model unit.</summary>
    public float Scale { get; }

    public float OffsetX { get; }

    public float OffsetY { get; }

    /// <param name="supersample">Samples per output unit; pan is given in output units.</param>
    public static MeshProjection Create(Mesh3D mesh, float width, float height, MeshView view, MeshFit fit, int supersample = 1)
    {
        var (right, up, toward) = ViewBasis(mesh.Up, view);
        var (scale, offsetX, offsetY) = Frame(mesh, right, up, view, fit, width, height, supersample);
        return new MeshProjection(right, up, toward, scale, offsetX, offsetY);
    }

    public Vector3 Project(Vector3 v) => new(OffsetX + Scale * Vector3.Dot(v, Right), OffsetY - Scale * Vector3.Dot(v, Up), Vector3.Dot(v, Toward));

    public Vector2 ToScreen(Vector3 v) => new(OffsetX + Scale * Vector3.Dot(v, Right), OffsetY - Scale * Vector3.Dot(v, Up));

    /// <summary>The line of sight through a screen point: a model point on it and the direction away from the viewer.</summary>
    public (Vector3 Origin, Vector3 Direction) Ray(Vector2 screen)
    {
        float x = (screen.X - OffsetX) / Scale;
        float y = (OffsetY - screen.Y) / Scale;
        return (Right * x + Up * y, -Toward);
    }

    private static (Vector3 Right, Vector3 Up, Vector3 Toward) ViewBasis(MeshUp meshUp, MeshView view)
    {
        var worldUp = meshUp == MeshUp.Z ? Vector3.UnitZ : Vector3.UnitY;
        var front = meshUp == MeshUp.Z ? -Vector3.UnitY : Vector3.UnitZ;
        // Stop just short of the poles, where "right" would flip.
        float azimuth = view.AzimuthDegrees * MathF.PI / 180f;
        float elevation = Math.Clamp(view.ElevationDegrees, -89.5f, 89.5f) * MathF.PI / 180f;

        var toward = Vector3.Normalize(
            front * MathF.Cos(azimuth) * MathF.Cos(elevation)
            + Vector3.UnitX * MathF.Sin(azimuth) * MathF.Cos(elevation)
            + worldUp * MathF.Sin(elevation));
        var right = Vector3.Normalize(Vector3.Cross(worldUp, toward));
        var up = Vector3.Cross(toward, right);
        return (right, up, toward);
    }

    private static (float Scale, float OffsetX, float OffsetY) Frame(Mesh3D mesh, Vector3 right, Vector3 up, MeshView view, MeshFit fit, float sampleWidth, float sampleHeight, int supersample)
    {
        float margin = MarginFraction * Math.Min(sampleWidth, sampleHeight);
        float centerX, centerY, scale;

        if (fit == MeshFit.Sphere)
        {
            float radius = Math.Max(mesh.Radius, 1e-6f);
            scale = (Math.Min(sampleWidth, sampleHeight) / 2f - margin) / radius;
            centerX = Vector3.Dot(mesh.Center, right);
            centerY = Vector3.Dot(mesh.Center, up);
        }
        else
        {
            // The projected vertices, not the bounding box corners: a box seen at an angle wastes a lot of space.
            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity, minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            foreach (var vertex in mesh.Vertices)
            {
                float x = Vector3.Dot(vertex, right);
                float y = Vector3.Dot(vertex, up);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }

            float extentX = Math.Max(maxX - minX, 1e-6f);
            float extentY = Math.Max(maxY - minY, 1e-6f);
            scale = Math.Min((sampleWidth - 2 * margin) / extentX, (sampleHeight - 2 * margin) / extentY);
            centerX = (minX + maxX) / 2;
            centerY = (minY + maxY) / 2;
        }

        scale *= Math.Max(view.Zoom, 1e-3f);
        float offsetX = sampleWidth / 2f - scale * centerX + view.PanX * supersample;
        float offsetY = sampleHeight / 2f + scale * centerY + view.PanY * supersample;
        return (scale, offsetX, offsetY);
    }
}
