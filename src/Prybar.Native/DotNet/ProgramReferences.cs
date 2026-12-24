namespace Prybar.Native.DotNet;

/// <summary>
/// A temporary folder with copies of the assemblies of one program and nothing else. ILSpy looks up references there, so
/// an unrelated file next to the program can neither lead it elsewhere nor keep it from the files that belong together.
/// </summary>
public sealed class ProgramReferences : IDisposable
{
    private readonly RunDirectory _work;

    public ProgramReferences(string folder, ProgramFileSet files, string projectDirectory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        _work = new RunDirectory(Path.Combine(projectDirectory, "native", "work"));
        try
        {
            // The folder of the run also has its lock file.
            FullPath = Directory.CreateDirectory(Path.Combine(_work.FullPath, "references")).FullName;
            foreach (var file in files.Assemblies)
            {
                ct.ThrowIfCancellationRequested();
                File.Copy(Path.Combine(folder, file), Path.Combine(FullPath, file));
            }
        }
        catch
        {
            _work.Dispose();
            throw;
        }
    }

    public string FullPath { get; }

    public void Dispose() => _work.Dispose();
}
