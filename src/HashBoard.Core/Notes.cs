using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HashBoard.Core;

/// <summary>Anything HashBoard keeps one file per item: notes, projects, checklist items.</summary>
public interface IFolderItem
{
    string Id { get; set; }
    DateTime Updated { get; set; }
}

/// <summary>
/// One JSON file per item in a folder, so one damaged file cannot take the others with it. Deleting moves an item
/// into a trash folder rather than erasing it; a file that can't be read is set aside in "broken", never deleted.
/// </summary>
public class FolderStore<T> where T : class, IFolderItem
{
    static readonly Regex IdPattern = new("^[0-9a-f]{32}$", RegexOptions.Compiled);

    public FolderStore(string folder) => Folder = folder;

    public string Folder { get; }
    public string TrashFolder => Path.Combine(Folder, "trash");

    public static bool IsId(string? id) => IdPattern.IsMatch(id ?? "");

    /// <summary>Every item, most recently changed first.</summary>
    public List<T> LoadAll()
    {
        var items = new List<T>();
        if (!Directory.Exists(Folder)) return items;
        foreach (var file in Directory.GetFiles(Folder, "*.json"))
        {
            try
            {
                var item = JsonSerializer.Deserialize<T>(File.ReadAllText(file), JsonFile.Options);
                if (item != null && IsId(item.Id)) items.Add(item);
                else SetAside(file);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                SetAside(file);
            }
        }
        return items.OrderByDescending(n => n.Updated).ToList();
    }

    /// <summary>One item by id, or null if there is no such item (or it can't be read).</summary>
    public T? Load(string id)
    {
        if (!IsId(id)) return null;
        var file = PathFor(id);
        try
        {
            if (!File.Exists(file)) return null;
            var item = JsonSerializer.Deserialize<T>(File.ReadAllText(file), JsonFile.Options);
            return item != null && item.Id == id ? item : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }

    /// <summary>Saves it and marks it as changed now (unless <paramref name="touch"/> is false).</summary>
    public void Save(T item, bool touch = true)
    {
        var file = PathFor(item.Id);
        if (touch) item.Updated = DateTime.Now;
        Directory.CreateDirectory(Folder);
        JsonFile.Save(file, item);
    }

    /// <summary>Moves an item to the trash folder. Nothing is erased.</summary>
    public void Trash(string id)
    {
        var file = PathFor(id);
        if (!File.Exists(file)) return;
        Directory.CreateDirectory(TrashFolder);
        File.Move(file, Path.Combine(TrashFolder, id + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json"), true);
    }

    void SetAside(string file)
    {
        try
        {
            var broken = Path.Combine(Folder, "broken");
            Directory.CreateDirectory(broken);
            File.Move(file, Path.Combine(broken, Path.GetFileName(file) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")), true);
        }
        catch (IOException) { /* leave it where it is; it will be tried again next time */ }
    }

    string PathFor(string id)
    {
        if (!IsId(id)) throw new ArgumentException("That is not an id HashBoard made.", nameof(id));
        return Path.Combine(Folder, id + ".json");
    }
}

/// <summary>A note you wrote here (or, later, one transcribed from your voice).</summary>
public sealed class UserNote : IFolderItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime Updated { get; set; } = DateTime.Now;
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    /// <summary>"typed" for notes you wrote, "voice" for transcribed ones.</summary>
    public string Source { get; set; } = "typed";
    /// <summary>The project this note belongs to, if any.</summary>
    public string? ProjectId { get; set; }

    public bool IsEmpty => Title.Trim().Length == 0 && Body.Trim().Length == 0;
}

/// <summary>Notes, one file each in the notes folder (part of the backup).</summary>
public sealed class NoteStore : FolderStore<UserNote>
{
    public NoteStore(string folder) : base(folder) { }

    /// <summary>Notes whose title or text contains the words, ignoring case. An empty search gives every note.</summary>
    public static IEnumerable<UserNote> Search(IEnumerable<UserNote> notes, string? query)
    {
        var q = (query ?? "").Trim();
        return q.Length == 0 ? notes : notes.Where(n => (n.Title + "\n" + n.Body).Contains(q, StringComparison.OrdinalIgnoreCase));
    }
}
