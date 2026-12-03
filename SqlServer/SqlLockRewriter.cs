using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace EntityFrameworkCore.Locking.SqlServer;

internal sealed record RewriteResult(string Sql, bool HasLocks, bool HasReadPast, int? Timeout);

internal static class SqlLockRewriter
{
    private static readonly HashSet<string> LockHints =
    [
        "ROWLOCK", "PAGLOCK", "TABLOCK", "TABLOCKX", "UPDLOCK", "XLOCK", "HOLDLOCK",
        "REPEATABLEREAD", "SERIALIZABLE", "READCOMMITTED", "READCOMMITTEDLOCK",
        "NOLOCK", "READUNCOMMITTED", "SNAPSHOT", "NOWAIT", "READPAST"
    ];

    internal static bool IsTagged(string sql) =>
        sql.Contains("-- " + LockMetadata.LockPrefix, StringComparison.Ordinal) ||
        sql.Contains("-- " + LockMetadata.TimeoutPrefix, StringComparison.Ordinal);

    internal static RewriteResult Rewrite(string sql, IModel model)
    {
        if (!IsTagged(sql)) return new(sql, false, false, null);
        var fragment = new TSql170Parser(true).Parse(new StringReader(sql), out var errors);
        if (errors.Count != 0)
            throw new InvalidOperationException("Cannot parse tagged SQL Server command: " +
                string.Join("; ", errors.Select(e => $"{e.Line}:{e.Column} {e.Message}")));

        var statements = ((TSqlScript)fragment).Batches.SelectMany(batch => batch.Statements).ToList();
        if (statements.Count == 0 || statements.Any(statement =>
                statement is not SelectStatement and not DeclareVariableStatement))
            throw new InvalidOperationException("SQL Server locking tags support SELECT reader queries only.");

        var requests = new List<LockRequest>();
        var timeouts = new HashSet<int>();
        foreach (var token in fragment.ScriptTokenStream.Where(t => t.TokenType == TSqlTokenType.SingleLineComment))
        {
            var tag = token.Text.StartsWith("-- ", StringComparison.Ordinal) ? token.Text[3..].TrimEnd() : "";
            if (tag.StartsWith(LockMetadata.LockPrefix, StringComparison.Ordinal))
            {
                try
                {
                    requests.Add(JsonSerializer.Deserialize<LockRequest>(
                        Convert.FromBase64String(tag[LockMetadata.LockPrefix.Length..]))
                        ?? throw new JsonException("Missing lock request."));
                }
                catch (Exception exception) when (exception is FormatException or JsonException)
                {
                    throw new InvalidOperationException("Invalid SQL Server lock marker.", exception);
                }
            }
            else if (tag.StartsWith(LockMetadata.TimeoutPrefix, StringComparison.Ordinal))
            {
                if (!int.TryParse(tag[LockMetadata.TimeoutPrefix.Length..], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var timeout) || timeout < -1)
                    throw new InvalidOperationException("Invalid SQL Server timeout marker.");
                timeouts.Add(timeout);
            }
        }

        if (timeouts.Count > 1)
            throw new InvalidOperationException("Conflicting query-source timeouts. Apply a final root WithLockTimeout call.");

        var visitor = new TableVisitor();
        fragment.Accept(visitor);
        var definitions = new Dictionary<NamedTableReference, string[]>();
        foreach (var request in requests)
        {
            var entity = model.FindEntityType(request.Entity)
                ?? throw new InvalidOperationException($"Lock root '{request.Entity}' is not mapped.");
            if (request.Navigation is not null)
                entity = entity.FindNavigation(request.Navigation)?.TargetEntityType
                    ?? throw new InvalidOperationException($"'{request.Navigation}' is not a supported mapped navigation.");
            var mappings = entity.GetTableMappings()
                .Select(m => (m.Table.Name, m.Table.Schema)).Distinct().ToList();
            if (mappings.Count != 1)
                throw new InvalidOperationException("A lock target must map to exactly one physical table.");
            var (table, schema) = mappings[0];
            if (schema is null && visitor.CteNames.Contains(table))
                throw new InvalidOperationException("An unqualified lock target collides with a common table expression.");
            var matches = visitor.Tables.Where(t =>
                t.SchemaObject.Identifiers.Count <= 2 &&
                t.SchemaObject.BaseIdentifier.Value == table &&
                t.SchemaObject.SchemaIdentifier?.Value == schema).ToList();
            if (matches.Count != 1)
                throw new InvalidOperationException(
                    $"Lock target '{schema}.{table}' is absent or ambiguous in this command. " +
                    "Self-joins and split commands with missing targets cannot be locked safely.");
            var hints = Hints(request);
            if (definitions.TryGetValue(matches[0], out var previous) && !previous.SequenceEqual(hints))
                throw new InvalidOperationException($"Conflicting lock requests for '{schema}.{table}'.");
            definitions[matches[0]] = hints;
        }

        var edits = new List<(int Start, int Length, string Text)>();
        foreach (var (table, hints) in definitions)
        {
            var existing = table.TableHints.Select(h => h.HintKind.ToString().ToUpperInvariant()).ToHashSet();
            if (existing.Any(h => LockHints.Contains(h) && !hints.Contains(h)))
                throw new InvalidOperationException("Existing table hints conflict with the requested lock.");
            var additional = hints.Where(h => !existing.Contains(h)).ToArray();
            if (additional.Length == 0) continue;

            var tokens = fragment.ScriptTokenStream;
            if (table.TableHints.Count == 0)
            {
                var last = tokens[table.LastTokenIndex];
                edits.Add((last.Offset + last.Text.Length, 0, " WITH (" + string.Join(", ", hints) + ")"));
            }
            else
            {
                var firstHint = table.TableHints[0].FirstTokenIndex;
                var open = firstHint - 1;
                while (open >= table.FirstTokenIndex && tokens[open].Text != "(") open--;
                if (open < table.FirstTokenIndex)
                    throw new InvalidOperationException("Cannot locate existing table-hint parentheses.");
                var start = open;
                for (var i = open - 1; i >= table.FirstTokenIndex; i--)
                {
                    if (tokens[i].TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.MultilineComment or TSqlTokenType.SingleLineComment) continue;
                    if (tokens[i].Text.Equals("WITH", StringComparison.OrdinalIgnoreCase)) start = i;
                    break;
                }
                var close = tokens[table.LastTokenIndex];
                if (close.Text != ")") throw new InvalidOperationException("Unsupported table-hint source shape.");
                var innerStart = tokens[open].Offset + 1;
                var inner = sql[innerStart..close.Offset];
                var prefix = start == open ? "WITH (" : sql[tokens[start].Offset..innerStart];
                edits.Add((tokens[start].Offset, close.Offset + 1 - tokens[start].Offset,
                    prefix + inner + ", " + string.Join(", ", additional) + ")"));
            }
        }

        var builder = new StringBuilder(sql);
        foreach (var edit in edits.OrderByDescending(e => e.Start))
            builder.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        return new(builder.ToString(), requests.Count != 0,
            definitions.Values.Any(h => h.Contains("READPAST")), timeouts.Count == 0 ? null : timeouts.Single());
    }

    private static string[] Hints(LockRequest request)
    {
        if (request.Table)
        {
            if (request.Wait != 0) throw new InvalidOperationException("Table locks use the standalone timeout API.");
            return request.Mode switch
            {
                0 => ["TABLOCK", "HOLDLOCK"],
                1 => ["TABLOCKX"],
                _ => throw new InvalidOperationException("Invalid SQL Server table-lock mode.")
            };
        }
        var mode = request.Mode switch
        {
            0 => "UPDLOCK",
            1 => "XLOCK",
            2 => "REPEATABLEREAD",
            _ => throw new InvalidOperationException("Invalid SQL Server row-lock mode.")
        };
        return request.Wait switch
        {
            0 => ["ROWLOCK", mode],
            1 => ["ROWLOCK", mode, "NOWAIT"],
            2 => ["ROWLOCK", mode, "READPAST"],
            _ => throw new InvalidOperationException("Invalid SQL Server row-lock wait mode.")
        };
    }

    internal sealed class TableVisitor : TSqlFragmentVisitor
    {
        internal List<NamedTableReference> Tables { get; } = [];
        internal HashSet<string> CteNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public override void ExplicitVisit(CommonTableExpression node)
        {
            CteNames.Add(node.ExpressionName.Value);
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(NamedTableReference node)
        {
            Tables.Add(node);
            base.ExplicitVisit(node);
        }
    }
}
