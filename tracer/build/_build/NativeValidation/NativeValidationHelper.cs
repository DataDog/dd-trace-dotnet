using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using DiffMatchPatch;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using static Nuke.Common.Utilities.StringExtensions;
using Logger = Serilog.Log;

namespace NativeValidation;

/// <summary>
/// Helper class for validating native libraries. The __libc_single_threaded check rejects that symbol.
/// Glibc version validation is a separate check.
/// </summary>
public class NativeValidationHelper
{
    static readonly string[] ForbiddenDynamicSymbols = { "__libc_single_threaded" };

    public NativeValidationHelper(Lazy<Tool> nm, bool isAlpine, AbsolutePath buildProjectDirectory)
    {
        Nm = nm;
        IsAlpine = isAlpine;
        BuildProjectDirectory = buildProjectDirectory;
    }

    AbsolutePath BuildProjectDirectory { get; }
    Lazy<Tool> Nm { get; }
    bool IsAlpine { get; }

    public void ValidateNativeLibraryCompatibility(
        AbsolutePath libraryPath,
        Version maximumAllowedGlibcVersion,
        string snapshotPrefix,
        IEnumerable<string> allowedSymbols = null,
        bool muslOnly = false)
    {
        var symbols = ReadDynamicSymbols(libraryPath, includeSymbolVersions: true);
        ValidateNoForbiddenDynamicSymbols(symbols, libraryPath);
        ValidateNativeLibraryGlibcCompatibility(symbols, libraryPath, maximumAllowedGlibcVersion, allowedSymbols);

        if (IsAlpine)
        {
            ValidateNativeSymbolsCore(symbols, libraryPath, snapshotPrefix, muslOnly);
        }
    }

    void ValidateNativeLibraryGlibcCompatibility(
        IReadOnlyList<NmSymbol> symbols,
        AbsolutePath libraryPath,
        Version maximumAllowedGlibcVersion,
        IEnumerable<string> allowedSymbols = null)
    {
        var filename = Path.GetFileNameWithoutExtension(libraryPath);
        var scanResult = GlibcSymbolVersionChecker.Scan(symbols, allowedSymbols);
        var maximumRequiredVersion = GlibcSymbolVersionChecker.GetMaximumVersion(scanResult);

        Logger.Information("Maximum required glibc version for {Filename} is {GlibcVersion}", filename, maximumRequiredVersion);

        GlibcSymbolVersionChecker.Validate(
            scanResult,
            maximumAllowedGlibcVersion,
            IsAlpine,
            filename);
    }

    public void ValidateNativeSymbols(AbsolutePath libraryPath, string snapshotNamePrefix)
    {
        var symbols = ReadDynamicSymbols(libraryPath, includeSymbolVersions: false);
        ValidateNoForbiddenDynamicSymbols(symbols, libraryPath);
        ValidateNativeSymbolsCore(symbols, libraryPath, snapshotNamePrefix, muslOnly: false);
    }

    public void ValidatePublishedUniversal(AbsolutePath libraryPath, Tool readElf, bool isArm64)
    {
        if (!File.Exists(libraryPath))
        {
            throw new FileNotFoundException($"Missing published Universal library: {libraryPath}");
        }

        // Both readelf and nm also accept archives and report the headers of their members.
        using var file = File.OpenRead(libraryPath);
        Span<byte> magic = stackalloc byte[4];
        if (file.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) != magic.Length || !magic.SequenceEqual("\u007fELF"u8))
        {
            throw new InvalidOperationException($"{libraryPath}: missing ELF magic.");
        }

        var output = readElf($"--wide --file-header --program-headers --section-headers --dynamic \"{libraryPath}\"",
                             environmentVariables: new Dictionary<string, string> { ["LC_ALL"] = "C" },
                             logOutput: false);
        var lines = new List<string>();
        foreach (var entry in output)
        {
            // readelf can report a corrupt section on stderr and still exit successfully.
            if (entry.Type != OutputType.Std)
            {
                throw new InvalidOperationException($"{libraryPath}: {entry.Text}");
            }

            // Both libraries resolve imports from the host process, not named dependencies.
            var line = entry.Text.Trim();
            if (line.Contains("(NEEDED)") || line.Contains("(FILTER)") || line.Contains("(AUXILIARY)")
             || line.Contains("(RPATH)") || line.Contains("(RUNPATH)"))
            {
                throw new InvalidOperationException($"{libraryPath}: unexpected dynamic entry: {line}");
            }

            lines.Add(line);
        }

        RequireHeader("Class", "ELF64");
        RequireHeader("Data", "2's complement, little endian");
        RequireHeader("Type", "DYN (Shared object file)");
        RequireHeader("Machine", isArm64 ? "AArch64" : "Advanced Micro Devices X86-64");
        if (!lines.Any(x => x.StartsWith("DYNAMIC ", StringComparison.Ordinal))
         || !lines.Any(x => x.Contains("(NULL)")))
        {
            throw new InvalidOperationException($"{libraryPath}: missing or incomplete ELF dynamic section.");
        }

        ValidateDynamicSymbolTable(lines, libraryPath, (ulong)file.Length);
        var symbols = ReadDynamicSymbols(libraryPath, includeSymbolVersions: true);
        if (symbols.Count == 0)
        {
            throw new InvalidOperationException($"{libraryPath}: no dynamic symbols found.");
        }

        ValidateNoForbiddenDynamicSymbols(symbols, libraryPath);
        var versionedImport = symbols.FirstOrDefault(x => x.IsUndefined && x.VersionName is not null);
        if (versionedImport is not null)
        {
            throw new InvalidOperationException($"{libraryPath}: unexpected versioned import: {versionedImport.VersionedName}");
        }

        void RequireHeader(string field, string expected)
        {
            var prefix = field + ":";
            var header = lines.FirstOrDefault(x => x.StartsWith(prefix, StringComparison.Ordinal));
            var actual = header?[prefix.Length..].Trim() ?? "<missing>";
            if (actual != expected)
            {
                throw new InvalidOperationException($"{libraryPath}: expected ELF {field} '{expected}', found '{actual}'.");
            }
        }
    }

    static void ValidateDynamicSymbolTable(IReadOnlyList<string> lines, AbsolutePath libraryPath, ulong fileLength)
    {
        // nm reads the section table, but the runtime follows DT_SYMTAB through a PT_LOAD mapping.
        var tags = lines.Where(x => x.Contains("(SYMTAB)")).ToArray();
        var sections = lines.Where(x => x.StartsWith('[') && x.Contains(" DYNSYM ")).ToArray();
        if (tags.Length != 1 || sections.Length != 1)
        {
            throw new InvalidOperationException($"{libraryPath}: expected one DT_SYMTAB and one DYNSYM section.");
        }

        // readelf -SW: [index] Name Type Address Offset Size ...
        var section = sections[0][(sections[0].IndexOf(']') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var address = Hex(tags[0].Split(' ')[^1]);
        if (section.Length < 5 || section[1] != "DYNSYM" || Hex(section[2]) != address)
        {
            throw new InvalidOperationException($"{libraryPath}: DT_SYMTAB 0x{address:x} does not match {sections[0]}.");
        }

        var offset = Hex(section[3]);
        var size = Hex(section[4]);
        foreach (var line in lines.Where(x => x.StartsWith("LOAD ", StringComparison.Ordinal)))
        {
            // readelf -lW: Type Offset VirtAddr PhysAddr FileSiz MemSiz ...
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 6)
            {
                throw new InvalidOperationException($"{libraryPath}: invalid PT_LOAD: {line}");
            }

            var fileOffset = Hex(fields[1]);
            var virtualAddress = Hex(fields[2]);
            var fileSize = Hex(fields[4]);
            var memorySize = Hex(fields[5]);
            if (offset < fileOffset || address < virtualAddress || offset - fileOffset != address - virtualAddress)
            {
                continue;
            }

            // Check the whole table, not just its first byte. Subtract to avoid wrapping a corrupt size.
            var validSegment = fileOffset <= fileLength && fileSize <= fileLength - fileOffset && fileSize <= memorySize;
            if (validSegment && size > 0 && size <= fileSize && offset - fileOffset <= fileSize - size)
            {
                return;
            }
        }

        throw new InvalidOperationException($"{libraryPath}: DT_SYMTAB 0x{address:x} is not backed by a PT_LOAD file range.");

        ulong Hex(string value)
        {
            var digits = value.StartsWith("0x", StringComparison.Ordinal) ? value.AsSpan(2) : value.AsSpan();
            return ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var result)
                       ? result
                       : throw new InvalidOperationException($"{libraryPath}: invalid ELF hexadecimal value '{value}'.");
        }
    }

    IReadOnlyList<NmSymbol> ReadDynamicSymbols(AbsolutePath libraryPath, bool includeSymbolVersions)
    {
        var symbolVersionArgument = includeSymbolVersions ? "--with-symbol-versions " : string.Empty;
        var output = Nm.Value($"{symbolVersionArgument}-D \"{libraryPath}\"", logOutput: false)
                       .Where(x => x.Type == OutputType.Std)
                       .Select(x => x.Text)
                       .ToList();

        Logger.Debug("NM output: {Output}", string.Join(Environment.NewLine, output));
        return NmSymbolParser.Parse(output);
    }

    void ValidateNoForbiddenDynamicSymbols(IReadOnlyList<NmSymbol> symbols, AbsolutePath libraryPath)
    {
        var forbiddenSymbols = NativeExportChecker.FindForbiddenSymbols(symbols, ForbiddenDynamicSymbols);
        if (forbiddenSymbols.Count == 0)
        {
            return;
        }

        var filename = Path.GetFileNameWithoutExtension(libraryPath);
        throw new InvalidOperationException(
            $"{filename} imports or exports symbols that are forbidden by the target libc contract:{Environment.NewLine}"
          + string.Join(Environment.NewLine, forbiddenSymbols.Select(x => $"  {x}")));
    }

    void ValidateNativeSymbolsCore(
        IReadOnlyList<NmSymbol> dynamicSymbols,
        AbsolutePath libraryPath,
        string snapshotNamePrefix,
        bool muslOnly)
    {
        // Gives output similar to this:
        // 0000000000006bc8 D DdDotnetFolder
        // 0000000000006bd0 D DdDotnetMuslFolder
        //                  w _ITM_deregisterTMCloneTable
        //                  w _ITM_registerTMCloneTable
        //                  w __cxa_finalize
        //                  w __deregister_frame_info
        //                  U __errno_location
        //                  U __tls_get_addr
        // 0000000000002d1b T _fini
        // 0000000000002d18 T _init
        // 0000000000003d70 T accept
        // 0000000000003e30 T accept4
        //                  U access
        //
        // The types of symbols are:
        // D: Data section symbol. These symbols are initialized global variables.
        // w: Weak symbol. These symbols are weakly referenced and can be overridden by other symbols.
        // U: Undefined symbol. These symbols are referenced in the file but defined elsewhere.
        // T: Text section symbol. These symbols are functions or executable code.
        // B: BSS (Block Started by Symbol) section symbol. These symbols are uninitialized global variables.
        //
        // We only care about the Undefined symbols - we don't want to accidentally add more of them.
        // Newer nm (binutils >= 2.35) prints ELF version tags by default (@GLIBC_2.17, @GCC_3.3);
        // older nm does not. NmSymbolParser exposes both bare and versioned names, so snapshots
        // and the musl allowlist use bare names while the glibc ceiling check uses versions.

        var symbols = dynamicSymbols
                     .Where(x => x.Type == 'U')
                     .Select(x => x.Name)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(x => x, StringComparer.Ordinal)
                     .ToList();

        var libraryName = Path.GetFileNameWithoutExtension(libraryPath);

        // Every library and executable we ship imports libc functions: no undefined symbol means nm
        // printed nothing usable, and the checks below would pass without checking anything.
        if (symbols.Count == 0)
        {
            throw new InvalidOperationException($"nm found no undefined symbols in {libraryName}: the symbol checks cannot run.");
        }

        var onlyHasValidAlpineSymbols = OnlyHasValidAlpineSymbols();
        // A null prefix checks the allowlist only.
        var hasValidSnapshot = snapshotNamePrefix is null || HasValidSnapshot();

        if (onlyHasValidAlpineSymbols && hasValidSnapshot)
        {
            return;
        }

        throw new Exception("There were problems with the symbols exposed by the native libraries. Please see previous messages for details");

        bool OnlyHasValidAlpineSymbols()
        {
            // muslOnly: the binary depends on libc alone (dd-dotnet), so neither libgcc nor libdatadog provides symbols.
            var allowedSymbols = muslOnly ? Symbols.Alpine3_14Musl : Symbols.Alpine3_14;

            // Otherwise, we assume all the ddog_ and blaze_ symbols are provided by libdatadog and leave it at that
            var missingSymbols = symbols
                                .Where(x => !(
                                                 (!muslOnly && (x.StartsWith("ddog_") || x.StartsWith("blaze_")))
                                              || allowedSymbols.Contains(x)))
                                .ToList();

            if (missingSymbols.Count == 0)
            {
                Logger.Information("All Undefined symbols in {LibraryName} are available in alpine:3.14", libraryName);
                return true;
            }

            var symbolList = string.Join(Environment.NewLine, missingSymbols);
            var providers = muslOnly ? "musl" : "musl or libgcc";
            Logger.Error("Found Undefined symbols in {LibraryName} which are not provided by {Providers}{Break}:{Symbols}", libraryName, providers, Environment.NewLine, symbolList);
            return false;
        }

        bool HasValidSnapshot()
        {
            var received = string.Join(Environment.NewLine, symbols);
            var verifiedPath = BuildProjectDirectory / nameof(NativeValidation) / $"{snapshotNamePrefix}.verified.txt";
            var verified = File.Exists(verifiedPath)
                               ? File.ReadAllText(verifiedPath).TrimEnd()
                               : string.Empty;

            Logger.Information("Comparing snapshot of Undefined symbols in the {LibraryName} using {Path}...", libraryName, verifiedPath);

            var dmp = new diff_match_patch();
            var diff = dmp.diff_main(verified, received);
            dmp.diff_cleanupSemantic(diff);

            var changedSymbols = diff
                                .Where(x => x.operation != Operation.EQUAL)
                                .Select(x => x.text.Trim())
                                .ToList();

            if (changedSymbols.Count == 0)
            {
                Logger.Information("No changes found in Undefined symbols in {LibraryName}", libraryName);
                return true;
            }

            // Print the expected values, so it's easier to copy-paste them into the snapshot file as required
            Logger.Information("Received snapshot for {LibraryName}{Break}{Symbols}", libraryName, Environment.NewLine, received);
            Logger.Information("Expected snapshot for {LibraryName}{Break}{Symbols}", libraryName, Environment.NewLine, verified);

            Logger.Information("Changed symbols for {LibraryName}:", libraryName);

            DiffHelper.PrintDiff(diff);

            Logger.Error("Found differences in undefined symbols in {LibraryName}. These are shown above as both a diff and the" +
                                "full expected snapshot. Verify that these changes are expected, and will not cause problems. " +
                                "Removing symbols is generally a safe operation, but adding them could cause crashes. " +
                                "If the new symbols are safe to add, update the snapshot file at {VerifiedPath} with the " +
                                "new values", libraryName, verifiedPath);

            return false;
        }
    }
}
