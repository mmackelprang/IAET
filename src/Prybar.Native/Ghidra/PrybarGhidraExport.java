// Prybar Ghidra headless post-script.
//
// Exports the analyzed program as JSON so Prybar can attach functions, call graphs, strings and
// (optionally) decompiled pseudocode to its knowledge base. Run through analyzeHeadless:
//
//   analyzeHeadless <projDir> <projName> -import <binary> -deleteProject \
//       -scriptPath <dir containing this file> \
//       -postScript PrybarGhidraExport.java <output.json> [decompile:true|false] [maxFunctions:N] [maxPseudocodeChars:N]
//
// The options use a colon because analyzeHeadless.bat splits its arguments at an equals sign.
//
// The script is read-only with respect to the binary: Ghidra works on its own ephemeral project
// database and never modifies the input file.
//
// @category Prybar

import java.io.FileWriter;
import java.io.IOException;
import java.io.Writer;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Comparator;
import java.util.HashSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.StringJoiner;

import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileOptions;
import ghidra.app.decompiler.DecompileResults;
import ghidra.app.script.GhidraScript;
import ghidra.framework.options.Options;
import ghidra.program.model.address.Address;
import ghidra.program.model.data.StringDataInstance;
import ghidra.program.model.listing.Bookmark;
import ghidra.program.model.listing.Data;
import ghidra.program.model.listing.DataIterator;
import ghidra.program.model.listing.Function;
import ghidra.program.model.listing.FunctionIterator;
import ghidra.program.model.listing.Program;
import ghidra.program.model.mem.MemoryBlock;
import ghidra.program.model.sourcemap.SourceMapEntry;
import ghidra.program.model.symbol.Reference;
import ghidra.program.model.symbol.ReferenceIterator;
import ghidra.program.model.symbol.SourceType;
import ghidra.program.model.symbol.Symbol;
import ghidra.program.model.symbol.SymbolIterator;
import ghidra.program.model.symbol.SymbolType;

public class PrybarGhidraExport extends GhidraScript {

    public static final String SCRIPT_VERSION = "3";

    // The same marks as in FunctionOrigin.cs, where a test compares them.
    private static final String[] LIBRARY_FOLDERS = {
        "/vc/include/", "/vc/tools/msvc/", "/crt_bld/", "/vc/crt/src/", "/vc98/crt/src/", "/vctools/crt", "/crts/ucrt/",
        "/windows kits/", "/microsoft sdks/", "/public/sdk/inc/",
        "/vc/atlmfc/", "/vc98/atl/", "/vc98/mfc/", "/vc98/include/"
    };
    private static final String[] LIBRARY_NAMES = { "std::", "_RTC_" };

    /** A function with what decides its place in the output. */
    private record Candidate(Function function, Set<String> sourcePaths, boolean functionId) {
        /** The program's own code, code of unknown origin, library code, stubs that only jump to another function. */
        int place() {
            if (function.isThunk()) return 3;
            for (String path : sourcePaths) {
                if (!isInLibraryFolder(path)) return 0;
            }
            if (!sourcePaths.isEmpty() || functionId) return 2;
            String name = function.getName(true);
            for (String start : LIBRARY_NAMES) {
                if (name.startsWith(start)) return 2;
            }
            return 1;
        }

        private static boolean isInLibraryFolder(String sourcePath) {
            String path = sourcePath.replace('\\', '/').toLowerCase(Locale.ROOT);
            for (String folder : LIBRARY_FOLDERS) {
                if (path.contains(folder)) return true;
            }
            return false;
        }
    }

    @Override
    protected void run() throws Exception {
        String[] args = getScriptArgs();
        if (args.length < 1) {
            printerr("PrybarGhidraExport: output path argument is required");
            return;
        }
        String outputPath = args[0];
        boolean decompile = false;
        int maxFunctions = 2000;
        int maxPseudocodeChars = 20000;
        for (int i = 1; i < args.length; i++) {
            String a = args[i];
            if (a.startsWith("decompile:")) {
                decompile = Boolean.parseBoolean(a.substring("decompile:".length()));
            } else if (a.startsWith("maxFunctions:")) {
                maxFunctions = Integer.parseInt(a.substring("maxFunctions:".length()));
            } else if (a.startsWith("maxPseudocodeChars:")) {
                maxPseudocodeChars = Integer.parseInt(a.substring("maxPseudocodeChars:".length()));
            }
        }

        DecompInterface decomp = null;
        if (decompile) {
            decomp = new DecompInterface();
            decomp.setOptions(new DecompileOptions());
            decomp.toggleCCode(true);
            decomp.toggleSyntaxTree(false);
            if (!decomp.openProgram(currentProgram)) {
                printerr("PrybarGhidraExport: decompiler failed to open program: " + decomp.getLastMessage());
                decomp = null;
            }
        }

        try (Writer w = new FileWriter(outputPath, java.nio.charset.StandardCharsets.UTF_8)) {
            w.write("{");
            w.write("\"scriptVersion\":\"" + SCRIPT_VERSION + "\",");
            w.write("\"program\":{");
            w.write("\"name\":" + q(currentProgram.getName()) + ",");
            w.write("\"executableFormat\":" + q(currentProgram.getExecutableFormat()) + ",");
            w.write("\"languageId\":" + q(currentProgram.getLanguageID().getIdAsString()) + ",");
            w.write("\"compilerSpecId\":" + q(currentProgram.getCompilerSpec().getCompilerSpecID().getIdAsString()) + ",");
            w.write("\"imageBase\":" + q("0x" + currentProgram.getImageBase().toString(false)) + ",");
            w.write("\"sha256\":" + q(nullToEmpty(currentProgram.getExecutableSHA256())) + ",");
            w.write("\"pdbLoaded\":" + isPdbLoaded());
            w.write("},");

            writeMemoryBlocks(w);
            w.write(",");
            writeStrings(w);
            w.write(",");
            writeExternalSymbols(w);
            w.write(",");
            writeFunctions(w, decomp, maxFunctions, maxPseudocodeChars);
            w.write("}");
        } finally {
            if (decomp != null) {
                decomp.dispose();
            }
        }
        println("PrybarGhidraExport: wrote " + outputPath);
    }

    private void writeMemoryBlocks(Writer w) throws IOException {
        w.write("\"memoryBlocks\":[");
        boolean first = true;
        for (MemoryBlock b : currentProgram.getMemory().getBlocks()) {
            if (!first) w.write(",");
            first = false;
            w.write("{\"name\":" + q(b.getName())
                + ",\"start\":" + q("0x" + b.getStart().toString(false))
                + ",\"size\":" + b.getSize()
                + ",\"read\":" + b.isRead()
                + ",\"write\":" + b.isWrite()
                + ",\"execute\":" + b.isExecute()
                + ",\"initialized\":" + b.isInitialized() + "}");
        }
        w.write("]");
    }

    private void writeStrings(Writer w) throws IOException {
        w.write("\"strings\":[");
        boolean first = true;
        DataIterator it = currentProgram.getListing().getDefinedData(true);
        int count = 0;
        while (it.hasNext() && !monitor.isCancelled() && count < 50000) {
            Data d = it.next();
            if (!d.hasStringValue()) continue;
            StringDataInstance sdi = StringDataInstance.getStringDataInstance(d);
            String value = sdi.getStringValue();
            if (value == null || value.isEmpty()) continue;
            if (!first) w.write(",");
            first = false;
            count++;
            w.write("{\"address\":" + q("0x" + d.getAddress().toString(false))
                + ",\"value\":" + q(value)
                + ",\"charset\":" + q(nullToEmpty(sdi.getCharsetName())) + "}");
        }
        w.write("]");
    }

    private void writeExternalSymbols(Writer w) throws IOException {
        w.write("\"externals\":[");
        boolean first = true;
        SymbolIterator it = currentProgram.getSymbolTable().getExternalSymbols();
        while (it.hasNext() && !monitor.isCancelled()) {
            Symbol s = it.next();
            if (!first) w.write(",");
            first = false;
            w.write("{\"name\":" + q(s.getName())
                + ",\"library\":" + q(s.getParentNamespace() == null ? "" : s.getParentNamespace().getName())
                + ",\"type\":" + q(s.getSymbolType() == SymbolType.FUNCTION ? "function" : "data") + "}");
        }
        w.write("]");
    }

    private void writeFunctions(Writer w, DecompInterface decomp, int maxFunctions, int maxPseudocodeChars) throws IOException {
        // The limit cuts from the end, so what says least about the program comes last.
        List<Candidate> ordered = new ArrayList<>();
        w.write("\"starts\":[");
        FunctionIterator it = currentProgram.getFunctionManager().getFunctions(true);
        boolean first = true;
        while (it.hasNext() && !monitor.isCancelled()) {
            Function f = it.next();
            if (!f.isExternal()) {
                if (!first) w.write(",");
                first = false;
                w.write(q("0x" + f.getEntryPoint().toString(false)));
            }
            ordered.add(new Candidate(f, sourcePaths(f), hasFunctionId(f)));
        }
        w.write("],");
        // Functions with the same place stay in the order of their addresses.
        ordered.sort(Comparator.comparingInt(Candidate::place));

        w.write("\"functions\":[");
        first = true;
        int count = 0;
        int total = ordered.size();
        for (Candidate c : ordered) {
            if (count >= maxFunctions || monitor.isCancelled()) break;
            Function f = c.function();
            count++;
            if (!first) w.write(",");
            first = false;

            w.write("{\"name\":" + q(f.getName())
                + ",\"fullName\":" + q(f.getName(true))
                + ",\"nameSource\":" + q(nameSource(f))
                + ",\"sourcePaths\":" + list(c.sourcePaths())
                + ",\"functionId\":" + c.functionId()
                + ",\"entry\":" + q("0x" + f.getEntryPoint().toString(false))
                + ",\"size\":" + f.getBody().getNumAddresses()
                + ",\"isThunk\":" + f.isThunk()
                + ",\"isExternal\":" + f.isExternal()
                + ",\"signature\":" + q(f.getPrototypeString(false, false)));

            w.write(",\"callers\":");
            writeNameList(w, f.getCallingFunctions(monitor));
            w.write(",\"callees\":");
            writeNameList(w, f.getCalledFunctions(monitor));

            w.write(",\"strings\":");
            writeReferencedStrings(w, f);

            if (decomp != null && !f.isExternal() && !f.isThunk()) {
                DecompileResults res = decomp.decompileFunction(f, 60, monitor);
                String code = res != null && res.decompileCompleted() && res.getDecompiledFunction() != null
                    ? res.getDecompiledFunction().getC() : null;
                if (code != null) {
                    if (code.length() > maxPseudocodeChars) {
                        // At the end of a line, because half a name could show a part of a path that is cut elsewhere.
                        int end = code.lastIndexOf('\n', maxPseudocodeChars);
                        if (end <= maxPseudocodeChars / 2) {
                            // The line is very long. No path in a name holds one of these characters.
                            end = maxPseudocodeChars;
                            while (end > 0 && !Character.isWhitespace(code.charAt(end - 1)) && "<>".indexOf(code.charAt(end - 1)) < 0) {
                                end--;
                            }
                        }
                        code = code.substring(0, end > 0 ? end : maxPseudocodeChars) + "\n/* ... truncated by Prybar (maxPseudocodeChars) ... */";
                    }
                    w.write(",\"pseudocode\":" + q(code));
                } else {
                    w.write(",\"pseudocode\":null,\"decompileError\":" + q(res == null ? "no result" : nullToEmpty(res.getErrorMessage())));
                }
            }
            w.write("}");
        }
        w.write("],");
        w.write("\"functionCount\":" + total + ",");
        w.write("\"functionsExported\":" + count + ",");
        w.write("\"truncated\":" + (total > count));
    }

    /** Where the shown name is from. A stub without a name of its own shows the name of the function it jumps to. */
    private static String nameSource(Function f) {
        Function named = f;
        if (f.isThunk() && f.getSymbol().getSource() == SourceType.DEFAULT) {
            Function target = f.getThunkedFunction(true);
            if (target != null) named = target;
        }
        return named.getSymbol().getSource().toString();
    }

    /**
     * The source files at the start of the function, as the debug file states them. An inlined header can be among them,
     * or the file of another function that the linker merged with this one.
     */
    private Set<String> sourcePaths(Function f) {
        Set<String> paths = new LinkedHashSet<>();
        try {
            for (SourceMapEntry e : currentProgram.getSourceFileManager().getSourceMapEntries(f.getEntryPoint())) {
                String path = e.getSourceFile().getPath();
                if (path != null && !path.isEmpty()) paths.add(path);
            }
        } catch (RuntimeException e) {
            // One damaged entry must not cost the whole export. A cancellation is a checked exception.
        }
        return paths;
    }

    /** Whether Ghidra recognized the code of a library function. */
    private boolean hasFunctionId(Function f) {
        try {
            for (Bookmark b : currentProgram.getBookmarkManager().getBookmarks(f.getEntryPoint())) {
                if (b.getCategory() != null && b.getCategory().contains("Function ID")) return true;
            }
        } catch (RuntimeException e) {
            // As above: the function then has no mark.
        }
        return false;
    }

    private boolean isPdbLoaded() {
        Options info = currentProgram.getOptions(Program.PROGRAM_INFO);
        return info.contains("PDB Loaded") && "true".equalsIgnoreCase(info.getValueAsString("PDB Loaded"));
    }

    private void writeNameList(Writer w, Set<Function> functions) throws IOException {
        List<String> names = new ArrayList<>();
        for (Function f : functions) names.add(f.getName());
        java.util.Collections.sort(names);
        w.write(list(names));
    }

    private static String list(Collection<String> texts) {
        StringJoiner joined = new StringJoiner(",", "[", "]");
        for (String text : texts) joined.add(q(text));
        return joined.toString();
    }

    private void writeReferencedStrings(Writer w, Function f) throws IOException {
        w.write("[");
        boolean first = true;
        Set<String> seen = new HashSet<>();
        ReferenceIterator refs = currentProgram.getReferenceManager().getReferenceIterator(f.getBody().getMinAddress());
        int budget = 20000;
        while (refs.hasNext() && budget-- > 0) {
            Reference r = refs.next();
            Address from = r.getFromAddress();
            if (!f.getBody().contains(from)) {
                if (from.compareTo(f.getBody().getMaxAddress()) > 0) break;
                continue;
            }
            Data d = currentProgram.getListing().getDataAt(r.getToAddress());
            if (d == null || !d.hasStringValue()) continue;
            String value = StringDataInstance.getStringDataInstance(d).getStringValue();
            if (value == null || value.isEmpty() || !seen.add(value)) continue;
            if (seen.size() > 64) break;
            if (!first) w.write(",");
            first = false;
            w.write(q(value));
        }
        w.write("]");
    }

    private static String nullToEmpty(String s) {
        return s == null ? "" : s;
    }

    private static String q(String s) {
        if (s == null) return "null";
        StringBuilder sb = new StringBuilder(s.length() + 2);
        sb.append('"');
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            switch (c) {
                case '"': sb.append("\\\""); break;
                case '\\': sb.append("\\\\"); break;
                case '\n': sb.append("\\n"); break;
                case '\r': sb.append("\\r"); break;
                case '\t': sb.append("\\t"); break;
                default:
                    if (c < 0x20 || c == 0x7F) {
                        sb.append(String.format("\\u%04x", (int) c));
                    } else {
                        sb.append(c);
                    }
            }
        }
        sb.append('"');
        return sb.toString();
    }
}
