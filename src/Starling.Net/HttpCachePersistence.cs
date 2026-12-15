// SPDX-License-Identifier: Apache-2.0
namespace Starling.Net;

/// <summary>Where a session keeps its automatic HTTP cache, independent of script Cache Storage.</summary>
public abstract record HttpCachePersistence
{
    private HttpCachePersistence() { }

    public sealed record InMemory : HttpCachePersistence;

    /// <summary>Restore responses on first use and save them at disposal. Use a private directory
    /// for one session at a time. The file contains unencrypted URLs, headers and bodies.</summary>
    public sealed record Directory : HttpCachePersistence
    {
        public Directory(string path)
        {
            Path = System.IO.Path.GetFullPath(path);
        }

        public string Path { get; }
        internal string FilePath => System.IO.Path.Combine(Path, "starling-http.cache");

        /// <summary>Discard the saved HTTP responses while the session is closed.</summary>
        public void Clear()
        {
            if (File.Exists(FilePath))
            {
                using var file = File.Open(FilePath, FileMode.Open, FileAccess.Write, FileShare.None);
                file.SetLength(0);
            }
        }
    }
}
