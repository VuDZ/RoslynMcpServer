using System.Text;
using Microsoft.CodeAnalysis;
using RoslynMcpServer.Services.Workspace.Models;

namespace RoslynMcpServer.Services.Workspace;

/// <summary>
/// Decodes a patch or prepares the exact bytes for an explicit edit of one file.
/// The caller holds the workspace lock while using the current project metadata and settings.
/// </summary>
internal sealed class SourceEditEncoding(
    string fullPath,
    SourceEncodingSettings settings,
    Solution? solution,
    IReadOnlyDictionary<ProjectId, ProjectLoadMetadata> projectMetadata,
    string? loadedPath,
    Action markProjectGraphStale)
{
    internal PatchFileText DecodePatch(byte[] bytes, (string Original, string Replacement) fragments)
    {
        var isCSharp = WorkspaceDiskPathFilter.IsCSharpSource(fullPath);
        if (SourceTextEncoding.DetectBomEncoding(bytes) is { } bom)
        {
            return DecodePatchFile(bytes, bom);
        }

        var declaration = isCSharp ? GetSourceEncodingForRead(bytes) : null;
        var readers = GetSourceCodePages().Distinct().ToArray();
        var unknownReader = isCSharp && declaration is null && readers.Length == 0;
        var script = unknownReader && bytes.AsSpan().StartsWith("#!"u8);

        // Finding disk readers can block workspace writes on large checkouts. Unowned patches can
        // use only portable fragments. See docs/fix-series-root-causes/mcp-followups-plan.md.
        if (unknownReader && !script && (!Ascii.IsValid(bytes)
            || !SourceTextEncoding.IsInvariantAscii(fragments.Original)
            || !SourceTextEncoding.IsInvariantAscii(fragments.Replacement)))
        {
            PersistedPayload.EncodeExactly(fragments.Replacement, SourceTextEncoding.BomFreeUtf8);
            throw UnknownBomFreeSource();
        }

        var source = DecodeSource(bytes, declaration, readers);
        if (unknownReader && (!script || (Ascii.IsValid(source.Text) && Ascii.IsValid(fragments.Replacement)))
            && (!SourceTextEncoding.IsUnshiftedAscii(source.Text)
                || (script && !SourceTextEncoding.IsInvariantAscii(fragments.Original))))
        {
            PersistedPayload.EncodeExactly(fragments.Replacement, source.Encoding);
            throw UnknownBomFreeSource(script);
        }

        return source;
    }

    internal ExplicitFileWrite PrepareWrite(
        string text,
        byte[]? originalBytes,
        (PatchFileText Source, bool HasUntouchedNonAscii, string Replacement)? patch)
    {
        var bom = SourceTextEncoding.DetectBomEncoding(originalBytes);
        var script = text.StartsWith("#!", StringComparison.Ordinal);
        if (!WorkspaceDiskPathFilter.IsCSharpSource(fullPath) || (!script && bom is not null))
        {
            var existingEncoding = patch?.Source.Encoding ?? bom ?? SourceTextEncoding.BomFreeUtf8;
            return new ExplicitFileWrite(fullPath, existingEncoding, PersistedPayload.FromText(text, existingEncoding), false);
        }

        var readers = GetSourceCodePages().Distinct().ToArray();
        var scriptEncoding = script ? SourceTextEncoding.GetShebangDirectiveEncoding(text, fullPath) : null;
        var declaration = scriptEncoding is null ? settings.Resolve(fullPath) : null;
        var declaredEncoding = script && declaration?.Encoding.Preamble.IsEmpty == false ? null : declaration?.Encoding;
        if (declaredEncoding is not null)
        {
            ValidateDeclaration(declaration!, readers);
        }

        if (patch is null && !script && declaredEncoding is null && readers.Length == 0
            && originalBytes is { Length: > 0 } before && !before.AsSpan().StartsWith("#!"u8))
        {
            return PrepareUnownedWrite(text, before);
        }

        var source = patch?.Source ?? ReadFullWriteSource(originalBytes, bom, declaration, readers);
        var hasUntouchedNonAscii = patch?.HasUntouchedNonAscii
            ?? (source is not null && !Ascii.IsValid(source.Text));
        var encoding = scriptEncoding ?? declaredEncoding ?? SelectUndeclaredWriteEncoding(
            text,
            originalBytes,
            patch,
            source,
            hasUntouchedNonAscii,
            script,
            readers);
        if (script && Ascii.IsValid(text) && scriptEncoding is null && declaredEncoding is null && readers.Length == 0)
        {
            readers = GetUnownedScriptReaders(text, patch);
        }

        if (encoding.Preamble.IsEmpty && encoding.CodePage != 65001 && !SourceTextEncoding.IsAsciiCompatible(encoding))
        {
            throw new InvalidDataException($"CodePage {encoding.CodePage} is incompatible with ASCII in this BOM-free source: {fullPath}");
        }

        if (script && patch?.HasUntouchedNonAscii == true && source!.Encoding.CodePage != encoding.CodePage)
        {
            throw new InvalidDataException($"A change to this C# script's CodePage would re-encode untouched text: {fullPath}. Rewrite the complete script explicitly.");
        }

        var allowUtf8Fallback = patch is null && !script && declaredEncoding is null && hasUntouchedNonAscii
            && encoding.Preamble.IsEmpty && readers.Length <= 1;
        var (writeEncoding, payload) = EncodeWrite(text, encoding, allowUtf8Fallback);
        if (writeEncoding.Preamble.IsEmpty)
        {
            ValidateBomFreeWrite(text, originalBytes, payload, hasUntouchedNonAscii && bom is null, readers);
        }

        var addedBom = bom is null && declaredEncoding is null
            && writeEncoding.CodePage == 65001 && !writeEncoding.Preamble.IsEmpty;
        return new ExplicitFileWrite(fullPath, writeEncoding, payload, addedBom);
    }

    private ExplicitFileWrite PrepareUnownedWrite(string text, byte[] before)
    {
        // A full replacement changes the entire source. An empty file still follows the creation rule.
        var portableEncoding = SourceTextEncoding.BomFreeUtf8;
        if (!Ascii.IsValid(before) || !IsPortableUnownedText(Encoding.ASCII.GetString(before)) || !IsPortableUnownedText(text))
        {
            PersistedPayload.EncodeExactly(text, portableEncoding);
            throw UnknownBomFreeSource();
        }

        return new ExplicitFileWrite(fullPath, portableEncoding, PersistedPayload.FromText(text, portableEncoding), false);
    }

    private int?[] GetUnownedScriptReaders(
        string text,
        (PatchFileText Source, bool HasUntouchedNonAscii, string Replacement)? patch)
    {
        if (patch is { } unowned && unowned.Source.Encoding.Preamble.IsEmpty)
        {
            EnsurePortableUnownedPatch(text, unowned.Replacement);
            return [];
        }

        if (!SourceTextEncoding.IsUnshiftedAscii(text) || !SourceTextEncoding.IsInvariantAscii(text.AsSpan(2)))
        {
            throw UnknownBomFreeSource(script: true);
        }

        return solution?.Projects
            .Where(project => project.Language == LanguageNames.CSharp)
            .Select(project => projectMetadata.GetValueOrDefault(project.Id).CodePage)
            .Distinct()
            .ToArray() ?? [];
    }

    private static (Encoding Encoding, byte[] Bytes) EncodeWrite(string text, Encoding encoding, bool allowUtf8Fallback)
    {
        try
        {
            return (encoding, PersistedPayload.FromText(text, encoding));
        }
        catch (IOException) when (allowUtf8Fallback)
        {
            // A full replacement supplies all the text and can safely abandon a legacy representation.
            encoding = Encoding.UTF8;
            return (encoding, PersistedPayload.FromText(text, encoding));
        }
    }

    private InvalidDataException UnknownBomFreeSource(bool script = false)
    {
        if (script)
        {
            return new InvalidDataException($"Cannot determine the encoding of this BOM-free C# script: {fullPath}. "
                + "Set `#:property CodePage` in the script or declare a BOM-free encoding for the file "
                + "using `charset` in `.editorconfig` or `sourceEncoding` in `RoslynMcp.jsonc`.");
        }

        const string DeclareEncoding = "If you own the repository, set `charset` under `[*.cs]` in the root `.editorconfig` "
            + "or set `sourceEncoding` in `RoslynMcp.jsonc`.";
        var message = $"Cannot determine how the owning project reads the BOM-free source: {fullPath}.";
        if (loadedPath is { } path)
        {
            if ((Path.GetDirectoryName(path) is { } directory
                && WorkspaceDiskPathFilter.IsPathUnderDirectory(fullPath, directory, InputPathCanon.Comparison))
                || (solution is not null
                    && WorkspaceDocumentDiskSync.FindContainingProject(solution, fullPath, InputPathCanon.Comparison) is not null))
            {
                return new InvalidDataException($"{message} No project in the loaded workspace `{path}` reads this file. {DeclareEncoding}");
            }

            message += $" The file is not part of the loaded workspace `{path}`.";
        }

        return new InvalidDataException(message
            + " Call `load_workspace` on the solution that contains this file before editing. "
            + DeclareEncoding);
    }

    private PatchFileText DecodeSource(
        byte[] bytes,
        DeclaredSourceEncoding? declaration,
        int?[] readers)
    {
        if (SourceTextEncoding.DetectBomEncoding(bytes) is { } bom)
        {
            return DecodePatchFile(bytes, bom);
        }

        var source = declaration is null ? null : DecodeDeclaredSource(bytes, declaration);
        int? detectedCodePage = null;
        foreach (var projectCodePage in readers)
        {
            // The cached text may have used a BOM that the editor has since removed. Use the
            // evaluated CodePage of the owning project. See docs/project-review-2026-11-25/task-29-p1-patch-fallback-code-page-hi.md.
            if (projectCodePage is not { } codePage)
            {
                if (declaration is not null)
                {
                    continue;
                }

                markProjectGraphStale();
                throw new InvalidDataException(
                    $"Cannot determine the project's source encoding for BOM-free file: {fullPath}. Run load_workspace to refresh project settings.");
            }

            if (codePage == 0)
            {
                // Like Roslyn's default source loader, try UTF-8 before the platform code page.
                // A cached document may predate an external conversion of the same text.
                // See docs/project-review-2026-11-25/task-37-p1-redetect-changed-source-encoding-hi.md.
                detectedCodePage ??= DetectBomFreeCodePage(bytes);
                codePage = detectedCodePage.Value;
            }

            if (source?.Encoding.CodePage == codePage)
            {
                continue;
            }

            var decoded = DecodePatchFile(bytes, SourceTextEncoding.WithoutBom(codePage));
            if (source is not null && !string.Equals(source.Text, decoded.Text, StringComparison.Ordinal))
            {
                // Different code pages may agree on ASCII bytes, but a patch needs one exact source text.
                markProjectGraphStale();
                throw new InvalidDataException(
                    $"The projects containing {fullPath} specify conflicting source encodings. Run load_workspace to inspect project settings.");
            }

            source ??= decoded;
        }

        return source ?? DecodePatchFile(bytes, SourceTextEncoding.BomFreeUtf8);
    }

    private PatchFileText DecodePatchFile(byte[] bytes, Encoding encoding)
    {
        var strict = (Encoding)encoding.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        strict.EncoderFallback = EncoderFallback.ExceptionFallback;
        var content = bytes.AsSpan(encoding.Preamble.Length);
        var text = strict.GetString(content);
        // Some legacy code pages decode multiple byte sequences to the same text. Rewriting
        // such a sequence would change bytes outside the match even with a strict decoder.
        if (encoding is not (UTF8Encoding or UnicodeEncoding or UTF32Encoding)
            && !content.SequenceEqual(strict.GetBytes(text)))
        {
            throw new InvalidDataException($"File cannot be decoded losslessly as {encoding.WebName}: {fullPath}");
        }

        return new PatchFileText(text, encoding, bytes);
    }

    private PatchFileText DecodeDeclaredSource(byte[] bytes, DeclaredSourceEncoding declaration)
    {
        try
        {
            return DecodePatchFile(bytes, SourceTextEncoding.WithoutBom(declaration.Encoding.CodePage));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            throw new InvalidDataException(
                $"Cannot decode {fullPath} in the encoding declared by '{declaration.Key}' in {declaration.Path}. "
                + "Correct the declaration or convert the existing file before editing.",
                ex);
        }
    }

    private DeclaredSourceEncoding? GetSourceEncodingForRead(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith("#!"u8))
        {
            // The directive header is ASCII even when the script body uses a legacy code page.
            if (SourceTextEncoding.GetShebangDirectiveEncoding(Encoding.Latin1.GetString(bytes), fullPath) is { } encoding)
            {
                return new DeclaredSourceEncoding(encoding, fullPath, "#:property CodePage");
            }

            var scriptSetting = settings.Resolve(fullPath);
            return scriptSetting?.Encoding.Preamble.IsEmpty == true ? scriptSetting : null;
        }

        return settings.Resolve(fullPath);
    }

    private IEnumerable<int?> GetSourceCodePages()
    {
        if (solution is null)
        {
            yield break;
        }

        foreach (var id in solution.GetDocumentIdsWithFilePath(fullPath))
        {
            // Only compiler inputs inherit their project's CodePage.
            if (solution.GetDocument(id) is { } document && InputPathCanon.Comparer.Equals(document.FilePath, fullPath))
            {
                yield return projectMetadata.GetValueOrDefault(document.Project.Id).CodePage;
            }
        }
    }

    private PatchFileText? ReadFullWriteSource(
        byte[]? bytes,
        Encoding? bom,
        DeclaredSourceEncoding? declaration,
        int?[] readers)
    {
        if (bytes is null)
        {
            return null;
        }

        var originalDeclaration = bom is not null ? null : bytes.AsSpan().StartsWith("#!"u8)
            ? GetSourceEncodingForRead(bytes)
            : declaration;
        if (originalDeclaration is not null)
        {
            return DecodeDeclaredSource(bytes, originalDeclaration);
        }

        if (Ascii.IsValid(bytes))
        {
            return null;
        }

        try
        {
            return DecodeSource(bytes, declaration: null, readers);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            // An explicit full replacement can use a BOM even when the previous encoding cannot be preserved.
            return null;
        }
    }

    private Encoding SelectUndeclaredWriteEncoding(
        string text,
        byte[]? originalBytes,
        (PatchFileText Source, bool HasUntouchedNonAscii, string Replacement)? patch,
        PatchFileText? source,
        bool hasUntouchedNonAscii,
        bool script,
        int?[] readers)
    {
        if (script)
        {
            return hasUntouchedNonAscii && source is not null
                ? SourceTextEncoding.WithoutBom(source.Encoding.CodePage)
                : SourceTextEncoding.BomFreeUtf8;
        }

        if (readers.Length == 0 && patch is { } unknown)
        {
            EnsurePortableUnownedPatch(text, unknown.Replacement);
            return SourceTextEncoding.BomFreeUtf8;
        }

        if (hasUntouchedNonAscii && source is not null)
        {
            return source.Encoding;
        }

        // A new file can get an owner with a different CodePage on the next load.
        return originalBytes is not null && (patch is not null || source is not null || Ascii.IsValid(originalBytes)) && Ascii.IsValid(text)
            && readers.Length > 0 && !readers.Contains(null)
            ? SourceTextEncoding.BomFreeUtf8
            : Encoding.UTF8;
    }

    private void EnsurePortableUnownedPatch(string text, string replacement)
    {
        // A BOM can reinterpret surviving national-variant bytes, so only portable fragments may change.
        if (!SourceTextEncoding.IsUnshiftedAscii(text) || !SourceTextEncoding.IsInvariantAscii(replacement))
        {
            PersistedPayload.FromText(text, SourceTextEncoding.BomFreeUtf8);
            throw UnknownBomFreeSource(script: text.StartsWith("#!", StringComparison.Ordinal));
        }
    }

    private static bool IsPortableUnownedText(string text) =>
        SourceTextEncoding.IsInvariantAscii(text) && SourceTextEncoding.IsUnshiftedAscii(text);

    private void ValidateDeclaration(DeclaredSourceEncoding declaration, int?[] readers)
    {
        if (readers.Any(page => page is > 0 && page != declaration.Encoding.CodePage))
        {
            throw new InvalidDataException(
                $"A project CodePage conflicts with '{declaration.Key}' in {declaration.Path} for {fullPath}. "
                + "Align the encoding declaration and project CodePage, then call load_workspace.");
        }
    }

    private void ValidateBomFreeWrite(
        string text,
        byte[]? before,
        byte[] after,
        bool hasUntouchedNonAscii,
        int?[] readers)
    {
        // A full rewrite counts the old non-ASCII text as untouched. ASCII output reads the same under every
        // ASCII-compatible reader, so a change in UTF-8 validity cannot alter it. Rejecting it blocked a complete
        // ASCII rewrite of a Latin-1 source.
        if (hasUntouchedNonAscii && before is not null && !Ascii.IsValid(after)
            && System.Text.Unicode.Utf8.IsValid(before) != System.Text.Unicode.Utf8.IsValid(after))
        {
            throw new InvalidDataException(
                $"Writing {fullPath} without a BOM would change UTF-8 auto-detection and could change untouched text. "
                + "The file was left unchanged. Confirm its encoding before converting and rewriting the complete source.");
        }

        foreach (var page in readers)
        {
            // An absent CodePage is not a known reader. Under the default, detect again on the candidate bytes.
            var codePage = page == 0 ? DetectBomFreeCodePage(after) : page;
            if (codePage is not { } known || (known == 65001 && Ascii.IsValid(text)) || ReadsLiteralText(known, after, text))
            {
                continue;
            }

            // Without a CodePage the compiler picks the encoding from the bytes. Name that choice
            // rather than a project setting the user never wrote.
            throw new InvalidDataException(page == 0
                ? $"A project has no CodePage, so the compiler would auto-detect this BOM-free source as code page {known} and read different text: {fullPath}. "
                    + "Set a project CodePage that matches the intended encoding and call load_workspace, or use a BOM-marked source."
                : $"A project's CodePage {known} cannot preserve the text of this BOM-free source: {fullPath}. "
                    + "Align the project CodePage values and call load_workspace, or use a BOM-marked source.");
        }
    }

    private static bool ReadsLiteralText(int codePage, byte[] bytes, string text)
    {
        try
        {
            var reader = (Encoding)SourceTextEncoding.WithoutBom(codePage).Clone();
            reader.DecoderFallback = DecoderFallback.ExceptionFallback;
            return string.Equals(reader.GetString(bytes), text, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static int DetectBomFreeCodePage(byte[] bytes) => System.Text.Unicode.Utf8.IsValid(bytes)
        ? Encoding.UTF8.CodePage
        : (CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.Default).CodePage;
}
