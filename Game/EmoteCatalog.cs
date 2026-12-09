using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace DJstudio.Game;

internal sealed record EmoteChoice(uint Id, string Name, string Command, uint Icon)
{
    public bool Matches(string query)
    {
        if (query.Length == 0)
            return true;
        if (uint.TryParse(query.TrimStart('#'), out var id))
            return Id == id;
        var command = query.TrimStart('/');
        return Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (command.Length != 0 && Command.TrimStart('/').Contains(command, StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed class EmoteCatalog(IDataManager data)
{
    public IReadOnlyList<EmoteChoice> Read(CancellationToken token)
    {
        var result = new List<EmoteChoice>();
        foreach (var row in data.GetExcelSheet<Emote>())
        {
            token.ThrowIfCancellationRequested();
            var name = row.Name.ExtractText();
            if (row.RowId == 0 || string.IsNullOrWhiteSpace(name))
                continue;
            var command = row.TextCommand.ValueNullable?.Command.ExtractText() ?? "";
            result.Add(new(row.RowId, name, command, row.Icon));
        }
        return result.OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(choice => choice.Id).ToArray();
    }
}
