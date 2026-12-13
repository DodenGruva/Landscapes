namespace VintageHorizons;

/// <summary>Outcome of draining pre-existing OpenGL error flags before a checked operation.</summary>
internal enum LodGlDrainStatus
{
    /// <summary><c>GL_NO_ERROR</c> was observed within the drain cap; attribution is clean.</summary>
    Clean,
    /// <summary>Every read up to the cap returned a non-zero error without observing <c>GL_CONTEXT_LOST</c>.</summary>
    Exhausted,
    /// <summary><c>GL_CONTEXT_LOST</c> (0x0507) was observed.</summary>
    ContextLost,
}

/// <summary>
/// Establishes an empty OpenGL error baseline before a self-contained diagnostic operation.
/// OpenGL error flags belong to the current context, so an error left by an earlier caller
/// says nothing about whether the operation being tested is valid. Reading and reporting all
/// incoming flags lets the operation attribute only the errors raised after its baseline.
/// </summary>
internal static class LodGlErrorIsolation
{
    internal const int MaxPreexistingErrors = 16;
    internal const int ContextLostError = 0x0507;

    internal static bool TryEstablishBaseline(
        Func<int> readError,
        out string advisory,
        out string failure)
    {
        ArgumentNullException.ThrowIfNull(readError);

        var observed = new List<int>();
        for (int i = 0; i <= MaxPreexistingErrors; i++)
        {
            int error = readError();
            if (error == 0)
            {
                advisory = Describe(observed);
                failure = "";
                return true;
            }

            observed.Add(error);
            if (error == ContextLostError)
            {
                advisory = Describe(observed);
                failure = "OpenGL context was lost (ContextLost)";
                return false;
            }
            if (i < MaxPreexistingErrors) continue;

            advisory = Describe(observed);
            failure = $"OpenGL error state did not clear after {MaxPreexistingErrors + 1} reads";
            return false;
        }

        advisory = Describe(observed);
        failure = "OpenGL error baseline could not be established";
        return false;
    }

    /// <summary>
    /// Zero-allocation fast-path drain for hot render boundaries: clears up to
    /// <see cref="MaxPreexistingErrors"/> queued GL flags from earlier renderers and logs the
    /// first occurrence once through <paramref name="warn"/> without tripping the caller's own
    /// failure latch.
    /// </summary>
    internal static int DrainPending(
        Func<int> readError,
        ref bool reported,
        Action<string> warn,
        string where) =>
        DrainPending(readError, ref reported, warn, where, out _);

    /// <summary>
    /// Zero-allocation fast-path drain that also reports whether a clean <c>GL_NO_ERROR</c>
    /// baseline was reached, the drain cap was exhausted, or <c>GL_CONTEXT_LOST</c> was observed.
    /// </summary>
    internal static int DrainPending(
        Func<int> readError,
        ref bool reported,
        Action<string> warn,
        string where,
        out LodGlDrainStatus status)
    {
        ArgumentNullException.ThrowIfNull(readError);
        int first = readError();
        if (first == 0)
        {
            status = LodGlDrainStatus.Clean;
            return 0;
        }

        int drained = 1;
        bool sawContextLost = first == ContextLostError;
        bool sawNoError = false;
        if (!sawContextLost)
        {
            for (int i = 1; i <= MaxPreexistingErrors; i++)
            {
                int next = readError();
                if (next == 0)
                {
                    sawNoError = true;
                    break;
                }
                drained++;
                if (next == ContextLostError)
                {
                    sawContextLost = true;
                    break;
                }
            }
        }

        status = sawContextLost
            ? LodGlDrainStatus.ContextLost
            : sawNoError
                ? LodGlDrainStatus.Clean
                : LodGlDrainStatus.Exhausted;

        if (!reported)
        {
            reported = true;
            string extra = drained > 1 ? $" (+{drained - 1} more)" : "";
            string suffix = status switch
            {
                LodGlDrainStatus.ContextLost => "; OpenGL context was lost.",
                LodGlDrainStatus.Exhausted => $"; error queue did not clear after {drained} reads.",
                _ => "; cleared here rather than attributed to this pass.",
            };
            warn($"[Landscapes] a GL error ({DescribeError(first)}{extra}) was already pending {where}{suffix}");
        }
        return drained;
    }

    static string Describe(IReadOnlyList<int> observed)
    {
        if (observed.Count == 0) return "";
        string names = string.Join(", ", observed.Distinct().Select(DescribeError));
        return $"drained {observed.Count} pre-existing OpenGL error flag(s) ({names})";
    }

    static string DescribeError(int error) => error switch
    {
        0x0500 => "InvalidEnum",
        0x0501 => "InvalidValue",
        0x0502 => "InvalidOperation",
        0x0505 => "OutOfMemory",
        0x0506 => "InvalidFramebufferOperation",
        0x0507 => "ContextLost",
        _ => $"0x{error:X}",
    };
}
