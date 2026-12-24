using System.Text.RegularExpressions;

namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine;

/// <summary>Renaming expression indexes, which are kept as named objects and not with the table's column indexes.</summary>
internal sealed partial class AlterTableRunner
{
    private ExclusionDef? ExpressionIndexOf(string table, string name) =>
        _catalog.FindObject("exclusion:" + name) is ExclusionDef found && Named(found.Table, table) ? found : null;

    private void RenameExpressionIndex(ExclusionDef index, string newName)
    {
        if (IndexNameTaken(newName))
        {
            throw NotSupported($"Index {newName} already exists.");
        }

        // The stored CREATE statement is what a backup writes, so it takes the new name too.
        var pattern = @"(\b(?:INDEX(?:\s+CONCURRENTLY)?(?:\s+IF\s+NOT\s+EXISTS)?|CONSTRAINT)\s+[""`\[]?)" + Regex.Escape(index.Name);
        var sql = new Regex(pattern, RegexOptions.IgnoreCase).Replace(index.Sql, match => match.Groups[1].Value + newName, 1);
        _catalog.SetObject("exclusion:" + index.Name, null);
        _catalog.SetObject("exclusion:" + newName, index with { Name = newName, Sql = sql });
    }
}
