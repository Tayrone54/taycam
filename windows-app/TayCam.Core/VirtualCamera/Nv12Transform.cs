namespace TayCam.Core.VirtualCamera;

/// <summary>
/// Rotação (0/90/180/270, sentido horário) e espelhamento horizontal de um
/// frame NV12 contíguo (plano Y seguido do plano UV interleaved, strides =
/// largura). É a mesma transformação que o preview aplica no BGRA, feita
/// aqui no NV12 que vai para a câmera virtual. Sem transformação, devolve o
/// próprio array. Dimensões precisam ser pares (exigência do NV12).
/// </summary>
public static class Nv12Transform
{
    public static (byte[] Data, int Width, int Height) Apply(
        byte[] nv12, int width, int height, int rotationDegrees, bool mirrored)
    {
        var rotation = ((rotationDegrees % 360) + 360) % 360;
        if (rotation == 0 && !mirrored)
            return (nv12, width, height);
        if (!SharedFrameLayout.IsValidSize(width, height)
            || nv12.Length < SharedFrameLayout.PayloadBytes(width, height))
            return (nv12, width, height);

        var swap = rotation is 90 or 270;
        var outWidth = swap ? height : width;
        var outHeight = swap ? width : height;
        var output = new byte[SharedFrameLayout.PayloadBytes(outWidth, outHeight)];

        // Plano Y: um byte por pixel.
        TransformPlane(nv12, offset: 0, width, height, bytesPerSample: 1,
            output, outOffset: 0, rotation, mirrored);

        // Plano UV: amostras de 2 bytes (U,V) numa grade width/2 x height/2.
        // Rotacionar/espelhar na grade de amostras mantém os pares U/V juntos.
        TransformPlane(nv12, offset: width * height, width / 2, height / 2,
            bytesPerSample: 2, output, outOffset: outWidth * outHeight,
            rotation, mirrored);

        return (output, outWidth, outHeight);
    }

    private static void TransformPlane(
        byte[] source, int offset, int width, int height, int bytesPerSample,
        byte[] destination, int outOffset, int rotation, bool mirrored)
    {
        var swap = rotation is 90 or 270;
        var outWidth = swap ? height : width;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var sx = mirrored ? width - 1 - x : x;
                var (dx, dy) = rotation switch
                {
                    90 => (height - 1 - y, x),
                    180 => (width - 1 - x, height - 1 - y),
                    270 => (y, width - 1 - x),
                    _ => (x, y),
                };
                var src = offset + (y * width + sx) * bytesPerSample;
                var dst = outOffset + (dy * outWidth + dx) * bytesPerSample;
                for (var b = 0; b < bytesPerSample; b++)
                    destination[dst + b] = source[src + b];
            }
        }
    }
}
