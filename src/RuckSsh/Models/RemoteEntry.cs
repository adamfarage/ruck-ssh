namespace RuckSsh.Models;

/// <summary>Remote file row (one line of sftp's "ls -la"). Links can be opened like folders; only real folders are removed with rmdir.</summary>
public record RemoteEntry(string Name, string FullPath, bool IsDirectory, bool IsLink, string SizeText);
