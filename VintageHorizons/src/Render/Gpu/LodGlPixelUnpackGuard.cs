using OpenTK.Graphics.OpenGL4;

namespace VintageHorizons;

/// <summary>
/// Captures, resets to clean client-memory upload defaults, and restores OpenGL pixel-unpack
/// state around 2D/3D texture uploads. A foreign <c>GL_PIXEL_UNPACK_BUFFER</c> binding or
/// non-zero row/image stride left by another renderer changes the meaning of client pointers
/// passed to <c>glTexImage2D</c>/<c>glTexImage3D</c> even when the GL error queue is clean.
/// </summary>
internal readonly struct LodGlPixelUnpackGuard
{
    readonly int prevUnpackBuffer;
    readonly int prevRowLength;
    readonly int prevSkipPixels;
    readonly int prevSkipRows;
    readonly int prevImageHeight;
    readonly int prevSkipImages;
    readonly int prevAlignment;
    readonly bool prevSwapBytes;
    readonly int appliedAlignment;
    readonly bool include3D;

    LodGlPixelUnpackGuard(
        int prevUnpackBuffer,
        int prevRowLength,
        int prevSkipPixels,
        int prevSkipRows,
        int prevImageHeight,
        int prevSkipImages,
        int prevAlignment,
        bool prevSwapBytes,
        int appliedAlignment,
        bool include3D)
    {
        this.prevUnpackBuffer = prevUnpackBuffer;
        this.prevRowLength = prevRowLength;
        this.prevSkipPixels = prevSkipPixels;
        this.prevSkipRows = prevSkipRows;
        this.prevImageHeight = prevImageHeight;
        this.prevSkipImages = prevSkipImages;
        this.prevAlignment = prevAlignment;
        this.prevSwapBytes = prevSwapBytes;
        this.appliedAlignment = appliedAlignment;
        this.include3D = include3D;
    }

    internal static LodGlPixelUnpackGuard CaptureAndReset(int alignment = 4, bool include3D = true)
    {
        int prevUnpackBuffer = GL.GetInteger(GetPName.PixelUnpackBufferBinding);
        int prevRowLength = GL.GetInteger(GetPName.UnpackRowLength);
        int prevSkipPixels = GL.GetInteger(GetPName.UnpackSkipPixels);
        int prevSkipRows = GL.GetInteger(GetPName.UnpackSkipRows);
        int prevImageHeight = include3D ? GL.GetInteger(GetPName.UnpackImageHeight) : 0;
        int prevSkipImages = include3D ? GL.GetInteger(GetPName.UnpackSkipImages) : 0;
        int prevAlignment = GL.GetInteger(GetPName.UnpackAlignment);
        bool prevSwapBytes = GL.GetBoolean(GetPName.UnpackSwapBytes);

        if (prevUnpackBuffer != 0) GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
        if (prevRowLength != 0) GL.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
        if (prevSkipPixels != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipPixels, 0);
        if (prevSkipRows != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipRows, 0);
        if (include3D)
        {
            if (prevImageHeight != 0) GL.PixelStore(PixelStoreParameter.UnpackImageHeight, 0);
            if (prevSkipImages != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipImages, 0);
        }
        if (prevAlignment != alignment) GL.PixelStore(PixelStoreParameter.UnpackAlignment, alignment);
        if (prevSwapBytes) GL.PixelStore(PixelStoreParameter.UnpackSwapBytes, 0);

        return new LodGlPixelUnpackGuard(
            prevUnpackBuffer, prevRowLength, prevSkipPixels, prevSkipRows,
            prevImageHeight, prevSkipImages, prevAlignment, prevSwapBytes, alignment, include3D);
    }

    internal void Restore()
    {
        if (prevSwapBytes) GL.PixelStore(PixelStoreParameter.UnpackSwapBytes, 1);
        if (prevAlignment != appliedAlignment)
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, prevAlignment);
        if (include3D)
        {
            if (prevSkipImages != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipImages, prevSkipImages);
            if (prevImageHeight != 0) GL.PixelStore(PixelStoreParameter.UnpackImageHeight, prevImageHeight);
        }
        if (prevSkipRows != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipRows, prevSkipRows);
        if (prevSkipPixels != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipPixels, prevSkipPixels);
        if (prevRowLength != 0) GL.PixelStore(PixelStoreParameter.UnpackRowLength, prevRowLength);
        if (prevUnpackBuffer != 0) GL.BindBuffer(BufferTarget.PixelUnpackBuffer, prevUnpackBuffer);
    }
}
