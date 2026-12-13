using System.Buffers.Binary;
using OpenTK.Graphics.OpenGL4;

namespace VintageHorizons;

/// <summary>
/// Packed-quad counterpart to <see cref="LodGpuOpenGlDrawBackend"/>. Section records keep
/// their existing instanced attributes; geometry is pulled from one tightly-packed SSBO
/// page with gl_VertexID. A reusable index pattern turns each record into four unique
/// corners and six triangle indices, avoiding the first experiment's six full shader
/// invocations while retaining MultiDrawElementsIndirect and the established cull layout.
/// </summary>
internal sealed class LodGpuOpenGlPackedDrawBackend : ILodGpuTwoPassDrawBackend
{
    const int RecordBinding = 1;
    const int PackedQuadBinding = 0;
    const int Pass2CommandBinding = 3;

    readonly ILodGlStateApi stateApi;
    readonly Action<string> warn;
    int vertexArray;
    int commandBuffer;
    int pass2CommandBuffer;
    int recordBuffer;
    int boxBuffer;
    int sharedIndexBuffer;
    int commandCapacity;
    int pass2CommandCapacity;
    int recordCapacity;
    int boxCapacity;
    int sharedIndexQuads;
    int errorChecksRemaining = 8;
    LodGlStateSnapshot state;
    LodGlStateSnapshot cullState;
    bool inPass;
    bool inCull;
    bool reported;

    public LodGpuOpenGlPackedDrawBackend(Action<string> warn, ILodGlStateApi? stateApi = null)
    {
        this.warn = warn;
        this.stateApi = stateApi ?? new LodOpenGlStateApi();
    }

    public bool Create()
    {
        if (vertexArray != 0) return true;
        vertexArray = GL.GenVertexArray();
        commandBuffer = GL.GenBuffer();
        pass2CommandBuffer = GL.GenBuffer();
        recordBuffer = GL.GenBuffer();
        boxBuffer = GL.GenBuffer();
        sharedIndexBuffer = GL.GenBuffer();
        if (vertexArray == 0 || commandBuffer == 0 || pass2CommandBuffer == 0 || recordBuffer == 0
            || boxBuffer == 0 || sharedIndexBuffer == 0)
            return Report("the driver refused a packed vertex array or buffer name");

        LodGlStateSnapshot incoming = LodGlStateGuard.Capture(stateApi, LodGlStateMask.VertexArray);
        try
        {
            GL.BindVertexArray(vertexArray);
            BindRecordAttribute(2, LodGpuSectionRecord.OriginOffset, integer: false);
            BindRecordAttribute(3, LodGpuSectionRecord.NoiseOriginOffset, integer: false);
            BindRecordAttribute(4, LodGpuSectionRecord.MaskOriginOffset, integer: true);
            BindRecordAttribute(5, LodGpuSectionRecord.OpenEdgesOffset, integer: false);
            GL.VertexBindingDivisor(RecordBinding, 1);

            ErrorCode error = GL.GetError();
            if (error != ErrorCode.NoError)
                return Report("packed vertex array setup raised " + error);
        }
        finally { Restore(incoming, "packed vertex array setup"); }

        return true;
    }

    void BindRecordAttribute(int location, int offset, bool integer)
    {
        GL.EnableVertexAttribArray(location);
        if (integer)
            GL.VertexAttribIFormat(location, 4, VertexAttribIntegerType.Int, offset);
        else
            GL.VertexAttribFormat(location, 4, VertexAttribType.Float, false, offset);
        GL.VertexAttribBinding(location, RecordBinding);
    }

    public bool UploadFrame(ReadOnlySpan<byte> commands, ReadOnlySpan<byte> records)
    {
        if (commands.Length == 0) return false;
        LodGlStateSnapshot incoming = LodGlStateGuard.Capture(
            stateApi, LodGlStateMask.CopyWriteBuffer);
        try
        {
            if (!TryRequiredQuadCapacity(commands, out int requiredQuads)) return false;
            return EnsureSharedIndices(requiredQuads)
                && Stream(commandBuffer, commands, ref commandCapacity, "packed commands")
                && Stream(recordBuffer, records, ref recordCapacity, "packed records");
        }
        finally { Restore(incoming, "packed frame upload"); }
    }

    bool TryRequiredQuadCapacity(ReadOnlySpan<byte> commands, out int requiredQuads)
    {
        requiredQuads = 0;
        if (commands.Length % LodGpuPackedIndirectCommand.StrideBytes != 0)
            return Report("the packed command upload had a partial command slot");

        for (int offset = 0; offset < commands.Length;
             offset += LodGpuPackedIndirectCommand.StrideBytes)
        {
            uint indexCount = BinaryPrimitives.ReadUInt32LittleEndian(
                commands[(offset + LodGpuPackedIndirectCommand.CountOffset)..]);
            if (indexCount % LodPackedQuadFormat.IndicesPerQuad != 0
                || indexCount / LodPackedQuadFormat.IndicesPerQuad > int.MaxValue)
                return Report("a packed command had an invalid reusable-index count");
            requiredQuads = Math.Max(requiredQuads,
                (int)(indexCount / LodPackedQuadFormat.IndicesPerQuad));
        }
        return requiredQuads > 0;
    }

    unsafe bool EnsureSharedIndices(int requiredQuads)
    {
        if (requiredQuads <= sharedIndexQuads) return true;

        int grown = Math.Max(256, sharedIndexQuads);
        while (grown < requiredQuads)
        {
            if (grown > int.MaxValue / 2)
            {
                grown = requiredQuads;
                break;
            }
            grown *= 2;
        }

        int indexCount;
        try { indexCount = checked(grown * LodPackedQuadFormat.IndicesPerQuad); }
        catch (OverflowException) { return Report("the reusable packed index pattern was too large"); }
        var indices = new uint[indexCount];
        LodGpuPackedIndexPattern.Fill(indices, grown);

        const BufferTarget target = BufferTarget.CopyWriteBuffer;
        GL.BindBuffer(target, sharedIndexBuffer);
        fixed (uint* source = indices)
            GL.BufferData(target, indexCount * sizeof(uint), (IntPtr)source,
                BufferUsageHint.StaticDraw);
        ErrorCode error = GL.GetError();
        if (error != ErrorCode.NoError)
            return Report($"uploading the reusable packed index pattern raised {error}");
        sharedIndexQuads = grown;
        return true;
    }

    unsafe bool Stream(int buffer, ReadOnlySpan<byte> data, ref int capacity, string what)
    {
        const BufferTarget target = BufferTarget.CopyWriteBuffer;
        GL.BindBuffer(target, buffer);
        bool grew = data.Length > capacity;
        if (grew) capacity = Math.Max(data.Length, capacity * 2);
        GL.BufferData(target, capacity, IntPtr.Zero, BufferUsageHint.StreamDraw);
        fixed (byte* source = data)
            GL.BufferSubData(target, IntPtr.Zero, data.Length, (IntPtr)source);
        if (grew || errorChecksRemaining > 0)
        {
            ErrorCode error = GL.GetError();
            if (error != ErrorCode.NoError)
                return Report($"uploading {data.Length} bytes of {what} raised {error}");
        }
        return true;
    }

    bool OrphanBuffer(int buffer, int requiredBytes, ref int capacity, BufferUsageHint hint, string what)
    {
        const BufferTarget target = BufferTarget.CopyWriteBuffer;
        GL.BindBuffer(target, buffer);
        bool grew = requiredBytes > capacity;
        if (grew) capacity = Math.Max(requiredBytes, capacity * 2);
        GL.BufferData(target, capacity, IntPtr.Zero, hint);
        if (grew || errorChecksRemaining > 0)
        {
            ErrorCode error = GL.GetError();
            if (error != ErrorCode.NoError)
                return Report($"allocating {requiredBytes} bytes of {what} raised {error}");
        }
        return true;
    }

    public bool BeginCull(ReadOnlySpan<byte> boxes)
    {
        if (commandBuffer == 0 || boxBuffer == 0 || boxes.Length == 0) return false;
        if (inCull) return Report("a packed cull pass was begun while one was already open");

        LodGlStateSnapshot incoming = LodGlStateGuard.Capture(
            stateApi, LodGlStateMask.CopyWriteBuffer);
        bool uploaded;
        try { uploaded = Stream(boxBuffer, boxes, ref boxCapacity, "packed cull boxes"); }
        finally { Restore(incoming, "packed cull box upload"); }
        if (!uploaded) return false;

        cullState = LodGlStateGuard.Capture(stateApi, LodGlStateMask.ShaderStorageBuffer);
        inCull = true;
        try
        {
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,
                LodGpuOpenGlDrawBackend.CullBoxBinding, boxBuffer);
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,
                LodGpuOpenGlDrawBackend.CullCommandBinding, commandBuffer);
            if (errorChecksRemaining > 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError)
                {
                    AbortCull("packed cull pass");
                    return Report("binding the packed cull pass raised " + error);
                }
            }
            return true;
        }
        catch (Exception e)
        {
            AbortCull("packed cull pass");
            return Report("binding the packed cull pass raised " + e.Message);
        }
    }

    public bool EndCull()
    {
        if (!inCull) return true;
        inCull = false;
        bool ok = true;
        try
        {
            GL.MemoryBarrier(MemoryBarrierFlags.CommandBarrierBit);
            if (errorChecksRemaining > 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError) ok = Report("the packed cull barrier raised " + error);
            }
        }
        finally
        {
            if (!Restore(cullState, "packed cull pass")) ok = false;
        }
        return ok;
    }

    public bool BeginTwoPassCull(ReadOnlySpan<byte> boxes, int commandBytes)
    {
        if (commandBuffer == 0 || pass2CommandBuffer == 0 || boxBuffer == 0
            || boxes.Length == 0 || commandBytes <= 0)
            return false;
        if (inCull) return Report("a two-pass cull was begun while one was already open");

        LodGlStateSnapshot incoming = LodGlStateGuard.Capture(
            stateApi, LodGlStateMask.CopyWriteBuffer);
        bool uploaded;
        try
        {
            uploaded = Stream(boxBuffer, boxes, ref boxCapacity, "packed cull boxes")
                && OrphanBuffer(pass2CommandBuffer, commandBytes, ref pass2CommandCapacity,
                    BufferUsageHint.StreamCopy, "pass-2 packed commands");
        }
        finally { Restore(incoming, "two-pass cull setup"); }
        if (!uploaded) return false;

        cullState = LodGlStateGuard.Capture(stateApi, LodGlStateMask.ShaderStorageBuffer);
        inCull = true;
        try
        {
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,
                LodGpuOpenGlDrawBackend.CullBoxBinding, boxBuffer);
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,
                LodGpuOpenGlDrawBackend.CullCommandBinding, commandBuffer);
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,
                Pass2CommandBinding, pass2CommandBuffer);
            if (errorChecksRemaining > 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError)
                {
                    AbortCull("two-pass cull pass");
                    return Report("binding the two-pass cull raised " + error);
                }
            }
            return true;
        }
        catch (Exception e)
        {
            AbortCull("two-pass cull pass");
            return Report("binding the two-pass cull raised " + e.Message);
        }
    }

    public bool EndTwoPassCull()
    {
        if (!inCull) return true;
        inCull = false;
        bool ok = true;
        try
        {
            GL.MemoryBarrier(MemoryBarrierFlags.CommandBarrierBit | MemoryBarrierFlags.ShaderStorageBarrierBit);
            if (errorChecksRemaining > 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError) ok = Report("the two-pass cull barrier raised " + error);
            }
        }
        finally
        {
            if (!Restore(cullState, "two-pass cull pass")) ok = false;
        }
        return ok;
    }

    public bool BeginPass2Cull()
    {
        if (pass2CommandBuffer == 0 || boxBuffer == 0) return false;
        if (inCull) return Report("a pass-2 cull was begun while one was already open");

        cullState = LodGlStateGuard.Capture(stateApi, LodGlStateMask.ShaderStorageBuffer);
        inCull = true;
        try
        {
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,
                LodGpuOpenGlDrawBackend.CullBoxBinding, boxBuffer);
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,
                LodGpuOpenGlDrawBackend.CullCommandBinding, pass2CommandBuffer);
            if (errorChecksRemaining > 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError)
                {
                    AbortCull("pass-2 cull pass");
                    return Report("binding the pass-2 cull raised " + error);
                }
            }
            return true;
        }
        catch (Exception e)
        {
            AbortCull("pass-2 cull pass");
            return Report("binding the pass-2 cull raised " + e.Message);
        }
    }

    void AbortCull(string what)
    {
        if (!inCull) return;
        inCull = false;
        Restore(cullState, what);
    }

    public bool EndPass2Cull() => EndCull();

    public bool BeginDraw() => BeginDrawCore(commandBuffer);

    public bool BeginDrawPass2() => BeginDrawCore(pass2CommandBuffer);

    bool BeginDrawCore(int activeCommandBuffer)
    {
        if (vertexArray == 0 || activeCommandBuffer == 0) return false;
        state = LodGlStateGuard.Capture(stateApi,
            LodGlStateMask.VertexArray | LodGlStateMask.DrawIndirectBuffer
            | LodGlStateMask.ShaderStorageBuffer);
        inPass = true;
        try
        {
            GL.BindVertexArray(vertexArray);
            // Element-array binding is state of this private VAO. Restoring the caller's VAO
            // restores its own element buffer without a separate global binding mutation.
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, sharedIndexBuffer);
            GL.BindVertexBuffer(RecordBinding, recordBuffer, IntPtr.Zero,
                LodGpuSectionRecord.StrideBytes);
            GL.BindBuffer(BufferTarget.DrawIndirectBuffer, activeCommandBuffer);
            if (errorChecksRemaining > 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError)
                {
                    EndDraw();
                    return Report("binding the packed indirect pass raised " + error);
                }
            }
            return true;
        }
        catch (Exception e)
        {
            EndDraw();
            return Report("binding the packed indirect pass raised " + e.Message);
        }
    }

    public bool DrawBatch(int packedPage, int unusedIndexPage, int firstCommand, int commandCount)
    {
        if (!inPass || packedPage == 0 || commandCount <= 0) return false;
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, PackedQuadBinding, packedPage);
        GL.MultiDrawElementsIndirect(
            PrimitiveType.Triangles,
            DrawElementsType.UnsignedInt,
            (IntPtr)((long)firstCommand * LodGpuPackedIndirectCommand.StrideBytes),
            commandCount,
            LodGpuPackedIndirectCommand.StrideBytes);
        if (errorChecksRemaining > 0)
        {
            ErrorCode error = GL.GetError();
            if (error != ErrorCode.NoError)
                return Report($"a packed multi-draw of {commandCount} commands raised {error}");
        }
        return true;
    }

    public bool EndDraw()
    {
        if (!inPass) return true;
        inPass = false;
        if (errorChecksRemaining > 0) errorChecksRemaining--;
        return Restore(state, "packed indirect pass");
    }

    public bool IsWarmingUp => vertexArray == 0 || errorChecksRemaining > 0;

    public bool WillCheckErrors(int commandBytes, int recordBytes, int boxBytes, int requiredQuads, bool twoPass) =>
        vertexArray == 0
        || errorChecksRemaining > 0
        || requiredQuads > sharedIndexQuads
        || commandBytes > commandCapacity
        || recordBytes > recordCapacity
        || boxBytes > boxCapacity
        || (twoPass && commandBytes > pass2CommandCapacity);

    bool Restore(in LodGlStateSnapshot snapshot, string what)
    {
        if (LodGlStateGuard.TryRestore(stateApi, snapshot, out string failure)) return true;
        return Report(what + " did not restore GL state exactly: " + failure);
    }

    bool Report(string message)
    {
        if (!reported)
        {
            reported = true;
            warn("[Landscapes] Packed indirect draw backend: " + message + ".");
        }
        return false;
    }

    public void Dispose()
    {
        inPass = false;
        inCull = false;
        try
        {
            if (commandBuffer != 0) GL.DeleteBuffer(commandBuffer);
            if (pass2CommandBuffer != 0) GL.DeleteBuffer(pass2CommandBuffer);
            if (recordBuffer != 0) GL.DeleteBuffer(recordBuffer);
            if (boxBuffer != 0) GL.DeleteBuffer(boxBuffer);
            if (sharedIndexBuffer != 0) GL.DeleteBuffer(sharedIndexBuffer);
            if (vertexArray != 0) GL.DeleteVertexArray(vertexArray);
        }
        catch { }
        commandBuffer = pass2CommandBuffer = recordBuffer = boxBuffer = sharedIndexBuffer = vertexArray = 0;
        commandCapacity = pass2CommandCapacity = recordCapacity = boxCapacity = 0;
        sharedIndexQuads = 0;
        errorChecksRemaining = 8;
    }
}
