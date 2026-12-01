using OpenTK.Graphics.OpenGL4;

namespace VintageHorizons;

[Flags]
internal enum LodGlStateMask
{
    None = 0,
    Program = 1 << 0,
    ShaderStorageBuffer = 1 << 1,
    Framebuffers = 1 << 2,
    Texture2DUnit0 = 1 << 3,
    CopyWriteBuffer = 1 << 4,
    VertexArray = 1 << 5,
    DrawIndirectBuffer = 1 << 6,
}

internal interface ILodGlStateApi
{
    int GetProgram();
    void UseProgram(int value);
    int GetGenericShaderStorageBuffer();
    int GetIndexedShaderStorageBuffer0();
    void BindIndexedShaderStorageBuffer0(int value);
    int GetIndexedShaderStorageBuffer1();
    void BindIndexedShaderStorageBuffer1(int value);
    int GetIndexedShaderStorageBuffer2();
    void BindIndexedShaderStorageBuffer2(int value);
    int GetIndexedShaderStorageBuffer3();
    void BindIndexedShaderStorageBuffer3(int value);
    void BindGenericShaderStorageBuffer(int value);
    int GetDrawFramebuffer();
    int GetReadFramebuffer();
    void BindDrawFramebuffer(int value);
    void BindReadFramebuffer(int value);
    int GetActiveTexture();
    void SetActiveTexture(int value);
    int GetTexture2D();
    void BindTexture2D(int value);
    int GetCopyWriteBuffer();
    void BindCopyWriteBuffer(int value);
    int GetVertexArray();
    void BindVertexArray(int value);
    int GetDrawIndirectBuffer();
    void BindDrawIndirectBuffer(int value);
}

internal sealed class LodOpenGlStateApi : ILodGlStateApi
{
    // GL_COPY_WRITE_BUFFER and GL_COPY_WRITE_BUFFER_BINDING share one token value, and the
    // game's OpenTK binding does not name the query form. Spelled out for the same reason
    // as the shader-storage size token in LodGpuCapabilities.
    const int CopyWriteBufferBindingToken = 0x8F37;

    public int GetProgram() => GL.GetInteger(GetPName.CurrentProgram);
    public void UseProgram(int value) => GL.UseProgram(value);
    public int GetGenericShaderStorageBuffer() =>
        GL.GetInteger(GetPName.ShaderStorageBufferBinding);
    public int GetIndexedShaderStorageBuffer0()
    {
        GL.GetInteger(GetIndexedPName.ShaderStorageBufferBinding, 0, out int value);
        return value;
    }
    public void BindIndexedShaderStorageBuffer0(int value) =>
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 0, value);
    public int GetIndexedShaderStorageBuffer1()
    {
        GL.GetInteger(GetIndexedPName.ShaderStorageBufferBinding, 1, out int value);
        return value;
    }
    public void BindIndexedShaderStorageBuffer1(int value) =>
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 1, value);
    public int GetIndexedShaderStorageBuffer2()
    {
        GL.GetInteger(GetIndexedPName.ShaderStorageBufferBinding, 2, out int value);
        return value;
    }
    public void BindIndexedShaderStorageBuffer2(int value) =>
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 2, value);
    public int GetIndexedShaderStorageBuffer3()
    {
        GL.GetInteger(GetIndexedPName.ShaderStorageBufferBinding, 3, out int value);
        return value;
    }
    public void BindIndexedShaderStorageBuffer3(int value) =>
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 3, value);
    public void BindGenericShaderStorageBuffer(int value) =>
        GL.BindBuffer(BufferTarget.ShaderStorageBuffer, value);
    public int GetDrawFramebuffer() => GL.GetInteger(GetPName.DrawFramebufferBinding);
    public int GetReadFramebuffer() => GL.GetInteger(GetPName.ReadFramebufferBinding);
    public void BindDrawFramebuffer(int value) =>
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, value);
    public void BindReadFramebuffer(int value) =>
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, value);
    public int GetActiveTexture() => GL.GetInteger(GetPName.ActiveTexture);
    public void SetActiveTexture(int value) => GL.ActiveTexture((TextureUnit)value);
    public int GetTexture2D() => GL.GetInteger(GetPName.TextureBinding2D);
    public void BindTexture2D(int value) => GL.BindTexture(TextureTarget.Texture2D, value);
    public int GetCopyWriteBuffer() => GL.GetInteger((GetPName)CopyWriteBufferBindingToken);
    public void BindCopyWriteBuffer(int value) =>
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, value);
    public int GetVertexArray() => GL.GetInteger(GetPName.VertexArrayBinding);
    public void BindVertexArray(int value) => GL.BindVertexArray(value);
    public int GetDrawIndirectBuffer() => GL.GetInteger(GetPName.DrawIndirectBufferBinding);
    public void BindDrawIndirectBuffer(int value) =>
        GL.BindBuffer(BufferTarget.DrawIndirectBuffer, value);
}

internal readonly record struct LodGlStateSnapshot(
    LodGlStateMask Mask,
    int Program,
    int GenericShaderStorageBuffer,
    int IndexedShaderStorageBuffer0,
    int IndexedShaderStorageBuffer1,
    int IndexedShaderStorageBuffer2,
    int IndexedShaderStorageBuffer3,
    int DrawFramebuffer,
    int ReadFramebuffer,
    int ActiveTexture,
    int Texture2DUnit0,
    int CopyWriteBuffer = 0,
    int VertexArray = 0,
    int DrawIndirectBuffer = 0);

/// <summary>Exact capture, ordered restore, and verification for GPU-owned GL state.</summary>
internal static class LodGlStateGuard
{
    internal const int Texture0 = 0x84C0;

    public static LodGlStateSnapshot Capture(ILodGlStateApi api, LodGlStateMask mask)
    {
        int program = 0;
        int generalSsbo = 0;
        int indexedSsbo = 0;
        int indexedSsbo1 = 0;
        int indexedSsbo2 = 0;
        int indexedSsbo3 = 0;
        int drawFramebuffer = 0;
        int readFramebuffer = 0;
        int activeTexture = 0;
        int texture2DUnit0 = 0;
        int copyWriteBuffer = 0;
        int vertexArray = 0;
        int drawIndirectBuffer = 0;

        if ((mask & LodGlStateMask.Program) != 0) program = api.GetProgram();
        if ((mask & LodGlStateMask.ShaderStorageBuffer) != 0)
        {
            generalSsbo = api.GetGenericShaderStorageBuffer();
            indexedSsbo = api.GetIndexedShaderStorageBuffer0();
            indexedSsbo1 = api.GetIndexedShaderStorageBuffer1();
            indexedSsbo2 = api.GetIndexedShaderStorageBuffer2();
            indexedSsbo3 = api.GetIndexedShaderStorageBuffer3();
        }
        if ((mask & LodGlStateMask.Framebuffers) != 0)
        {
            drawFramebuffer = api.GetDrawFramebuffer();
            readFramebuffer = api.GetReadFramebuffer();
        }
        if ((mask & LodGlStateMask.Texture2DUnit0) != 0)
        {
            activeTexture = api.GetActiveTexture();
            try
            {
                api.SetActiveTexture(Texture0);
                texture2DUnit0 = api.GetTexture2D();
            }
            finally { api.SetActiveTexture(activeTexture); }
        }
        if ((mask & LodGlStateMask.CopyWriteBuffer) != 0)
            copyWriteBuffer = api.GetCopyWriteBuffer();
        // The vertex array is captured last and restored first: it carries the element
        // binding with it, so putting the incoming array back also puts back an element
        // buffer this code never has to name.
        if ((mask & LodGlStateMask.VertexArray) != 0) vertexArray = api.GetVertexArray();
        if ((mask & LodGlStateMask.DrawIndirectBuffer) != 0)
            drawIndirectBuffer = api.GetDrawIndirectBuffer();

        return new(mask, program, generalSsbo, indexedSsbo, indexedSsbo1, indexedSsbo2,
            indexedSsbo3, drawFramebuffer,
            readFramebuffer, activeTexture, texture2DUnit0, copyWriteBuffer, vertexArray,
            drawIndirectBuffer);
    }

    /// <summary>
    /// Diagnostic switch that reads every restored GL binding back after <see cref="TryRestore"/>.
    /// Off on steady frames to avoid ~100+ synchronous GL state queries per frame; startup
    /// probes explicitly request verification, and setting
    /// <c>VINTAGEHORIZONS_GL_VERIFY_RESTORE=1</c> enables it globally.
    /// </summary>
    public static bool VerifyRestores { get; set; } =
        Environment.GetEnvironmentVariable("VINTAGEHORIZONS_GL_VERIFY_RESTORE") == "1";

    public static bool TryRestore(
        ILodGlStateApi api, in LodGlStateSnapshot state, out string failure) =>
        TryRestore(api, state, out failure, VerifyRestores);

    public static bool TryRestore(
        ILodGlStateApi api, in LodGlStateSnapshot state, out string failure, bool verify)
    {
        try
        {
            if ((state.Mask & LodGlStateMask.Program) != 0)
                api.UseProgram(state.Program);
            if ((state.Mask & LodGlStateMask.ShaderStorageBuffer) != 0)
            {
                // BindBufferBase also changes the generic binding. Indexed must be first.
                //
                // All four slots used by the compute paths: boxes, results/commands, sampled
                // aggregate counters, and the explicitly armed flicker stream. BindBufferBase
                // also moves the generic binding, which is why that binding is restored last.
                api.BindIndexedShaderStorageBuffer0(state.IndexedShaderStorageBuffer0);
                api.BindIndexedShaderStorageBuffer1(state.IndexedShaderStorageBuffer1);
                api.BindIndexedShaderStorageBuffer2(state.IndexedShaderStorageBuffer2);
                api.BindIndexedShaderStorageBuffer3(state.IndexedShaderStorageBuffer3);
                api.BindGenericShaderStorageBuffer(state.GenericShaderStorageBuffer);
            }
            if ((state.Mask & LodGlStateMask.Framebuffers) != 0)
            {
                api.BindDrawFramebuffer(state.DrawFramebuffer);
                api.BindReadFramebuffer(state.ReadFramebuffer);
            }
            if ((state.Mask & LodGlStateMask.Texture2DUnit0) != 0)
            {
                api.SetActiveTexture(Texture0);
                api.BindTexture2D(state.Texture2DUnit0);
                api.SetActiveTexture(state.ActiveTexture);
            }
            if ((state.Mask & LodGlStateMask.CopyWriteBuffer) != 0)
                api.BindCopyWriteBuffer(state.CopyWriteBuffer);
            if ((state.Mask & LodGlStateMask.VertexArray) != 0)
                api.BindVertexArray(state.VertexArray);
            if ((state.Mask & LodGlStateMask.DrawIndirectBuffer) != 0)
                api.BindDrawIndirectBuffer(state.DrawIndirectBuffer);

            if (!verify)
            {
                failure = "";
                return true;
            }

            if ((state.Mask & LodGlStateMask.Program) != 0
                && api.GetProgram() != state.Program)
                return Fail("program binding did not match its incoming value", out failure);
            if ((state.Mask & LodGlStateMask.ShaderStorageBuffer) != 0
                && (api.GetGenericShaderStorageBuffer() != state.GenericShaderStorageBuffer
                    || api.GetIndexedShaderStorageBuffer0() != state.IndexedShaderStorageBuffer0
                    || api.GetIndexedShaderStorageBuffer1() != state.IndexedShaderStorageBuffer1
                    || api.GetIndexedShaderStorageBuffer2() != state.IndexedShaderStorageBuffer2
                    || api.GetIndexedShaderStorageBuffer3() != state.IndexedShaderStorageBuffer3))
                return Fail("generic or indexed SSBO binding did not match its incoming value",
                    out failure);
            if ((state.Mask & LodGlStateMask.Framebuffers) != 0
                && (api.GetDrawFramebuffer() != state.DrawFramebuffer
                    || api.GetReadFramebuffer() != state.ReadFramebuffer))
                return Fail("framebuffer bindings did not match their incoming values", out failure);
            if ((state.Mask & LodGlStateMask.Texture2DUnit0) != 0)
            {
                int active = api.GetActiveTexture();
                int texture;
                try
                {
                    api.SetActiveTexture(Texture0);
                    texture = api.GetTexture2D();
                }
                finally { api.SetActiveTexture(active); }
                if (texture != state.Texture2DUnit0)
                    return Fail("texture-unit-zero binding did not match its incoming value",
                        out failure);
                if (api.GetActiveTexture() != state.ActiveTexture)
                    return Fail("active texture unit did not match its incoming value", out failure);
            }
            if ((state.Mask & LodGlStateMask.CopyWriteBuffer) != 0
                && api.GetCopyWriteBuffer() != state.CopyWriteBuffer)
                return Fail("copy-write buffer binding did not match its incoming value",
                    out failure);
            if ((state.Mask & LodGlStateMask.VertexArray) != 0
                && api.GetVertexArray() != state.VertexArray)
                return Fail("vertex array binding did not match its incoming value",
                    out failure);
            if ((state.Mask & LodGlStateMask.DrawIndirectBuffer) != 0
                && api.GetDrawIndirectBuffer() != state.DrawIndirectBuffer)
                return Fail("draw indirect binding did not match its incoming value",
                    out failure);

            failure = "";
            return true;
        }
        catch (Exception e)
        {
            failure = e.Message;
            return false;
        }
    }

    static bool Fail(string reason, out string failure)
    {
        failure = reason;
        return false;
    }
}
