namespace TNagy.EntityFrameworkCore.RelationalInMemory.Engine.Sql;

/// <summary>Disabled and unvalidated constraints and triggers, deferrable keys, ownership and DENY.</summary>
internal sealed partial class Parser
{
    // What was written after the constraint being read: DEFERRABLE, INITIALLY DEFERRED, NOT VALID and DISABLE.
    private bool _deferrable;
    private bool _initiallyDeferred;
    private bool _notValid;
    private bool _disabled;

    // SQL Server's WITH NOCHECK, which covers everything the following ADD adds.
    private bool _noCheck;

    private bool IsSqlServerFamily =>
        _compatibility is RelationalInMemoryCompatibility.SqlServer or RelationalInMemoryCompatibility.AzureSynapse or RelationalInMemoryCompatibility.Sybase;

    private Statement? Limits()
    {
        _noCheck = false;
        ResetTiming();
        if (IsWord("SET") && IsWord("CONSTRAINTS", 1))
        {
            throw NotSupported("SET CONSTRAINTS is not supported. Declare the key INITIALLY DEFERRED or INITIALLY IMMEDIATE.");
        }

        if (ForeignKeyChecks() is { } checks)
        {
            return checks;
        }

        if (IsWord("DENY"))
        {
            return IsSqlServerFamily ? Permission() : throw NotSupported("DENY is SQL Server only. Use REVOKE.");
        }

        // SQL Server: DISABLE | ENABLE TRIGGER name | ALL ON table.
        if ((IsWord("DISABLE") || IsWord("ENABLE")) && IsWord("TRIGGER", 1))
        {
            var enabled = Advance().Text.Equals("ENABLE", StringComparison.OrdinalIgnoreCase);
            _index++;
            var name = AcceptWord("ALL") ? null : ObjectName();
            ExpectWord("ON");
            return new AlterTableStmt(ObjectName(), [new TriggerStateAction(name, enabled, Internal: false)]);
        }

        // Oracle: ALTER TRIGGER name DISABLE | ENABLE.
        if (IsWord("ALTER") && IsWord("TRIGGER", 1) && (IsWord("DISABLE", 3) || IsWord("ENABLE", 3)))
        {
            _index += 2;
            var name = Identifier();
            var enabled = Advance().Text.Equals("ENABLE", StringComparison.OrdinalIgnoreCase);
            var trigger = _find?.Invoke("trigger:" + name) as TriggerDef
                ?? throw new RelationalInMemoryException(RelationalInMemoryErrorCode.NotFound, $"No trigger named {name}.");
            return new AlterTableStmt(trigger.Table, [new TriggerStateAction(name, enabled, Internal: false)]);
        }

        return Ownership();
    }

    /// <summary>ALTER object OWNER TO role (tables are read with the other ALTER TABLE actions) and ALTER AUTHORIZATION.</summary>
    private Statement? Ownership()
    {
        if (IsWord("ALTER") && IsWord("AUTHORIZATION", 1) && IsWord("ON", 2))
        {
            _index += 3;
            var kind = PermissionKind.Object;
            if (AcceptWord("SCHEMA"))
            {
                kind = PermissionKind.Schema;
            }
            else
            {
                _ = AcceptWord("OBJECT");
            }

            _ = AcceptSymbol("::");
            var name = ObjectName();
            ExpectWord("TO");
            return new ChangeOwnerStmt(name, kind, RoleName());
        }

        if (!IsWord("ALTER") || IsWord("TABLE", 1))
        {
            return null;
        }

        var start = _index;
        _index++;
        _ = AcceptWord("MATERIALIZED");
        PermissionKind? found = AcceptWord("VIEW") ? PermissionKind.Object
            : AcceptWord("SEQUENCE") ? PermissionKind.Sequence
            : AcceptWord("FUNCTION") || AcceptWord("PROCEDURE") || AcceptWord("ROUTINE") ? PermissionKind.Routine
            : AcceptWord("SCHEMA") ? PermissionKind.Schema
            : null;
        if (found is { } objectKind)
        {
            var name = ObjectName();
            if (IsSymbol("("))
            {
                SkipParentheses();
            }

            if (IsWord("OWNER") && IsWord("TO", 1))
            {
                _index += 2;
                return new ChangeOwnerStmt(name, objectKind, RoleName());
            }
        }

        _index = start;
        return null;
    }

    /// <summary>MySQL's SET [SESSION] foreign_key_checks = 0 | 1.</summary>
    private Statement? ForeignKeyChecks()
    {
        if (!IsMySqlFamily || !IsWord("SET"))
        {
            return null;
        }

        for (var k = 1; k < 4 && Peek(k).Kind != TokenKind.End; k++)
        {
            var text = Peek(k).Text;
            if (!text.EndsWith("foreign_key_checks", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (text.Contains("GLOBAL", StringComparison.OrdinalIgnoreCase) || IsWord("GLOBAL", 1))
            {
                throw NotSupported("Only the session's foreign_key_checks can be set.");
            }

            _index += k + 1;
            if (!AcceptSymbol("=") && !AcceptSymbol(":="))
            {
                throw Error("Expected = after foreign_key_checks");
            }

            var value = Advance().Text.ToUpperInvariant() switch
            {
                "0" or "OFF" or "FALSE" => false,
                "1" or "ON" or "TRUE" => true,
                _ => throw NotSupported("foreign_key_checks can be set to 0 or 1."),
            };
            return Peek().Kind == TokenKind.End || IsSymbol(";")
                ? new SetForeignKeyChecksStmt(value)
                : throw NotSupported("Set foreign_key_checks in a statement of its own.");
        }

        return null;
    }

    /// <summary>The ALTER TABLE actions that disable, enable and validate constraints and triggers.</summary>
    private bool ConstraintStateActions(List<AlterAction> actions)
    {
        // SQL Server: [WITH CHECK | NOCHECK] CHECK | NOCHECK CONSTRAINT name, ... | ALL.
        var withCheck = IsWord("WITH") && IsWord("CHECK", 1) && IsWord("CHECK", 2);
        var withNoCheck = IsWord("WITH") && IsWord("NOCHECK", 1) && IsWord("CHECK", 2);
        var offset = withCheck || withNoCheck ? 2 : 0;
        if ((IsWord("CHECK", offset) || IsWord("NOCHECK", offset)) && IsWord("CONSTRAINT", offset + 1))
        {
            _index += offset;
            var enabled = Advance().Text.Equals("CHECK", StringComparison.OrdinalIgnoreCase);
            _index++;
            if (!enabled && !IsSqlServerFamily)
            {
                throw NotSupported("NOCHECK CONSTRAINT is SQL Server only.");
            }

            if (AcceptWord("ALL"))
            {
                actions.Add(new ConstraintStateAction(null, enabled, withCheck));
                return true;
            }

            do
            {
                actions.Add(new ConstraintStateAction(Identifier(), enabled, withCheck));
            }
            while (AcceptListItem());
            return true;
        }

        if (IsWord("VALIDATE") && IsWord("CONSTRAINT", 1))
        {
            _index += 2;
            actions.Add(new ConstraintStateAction(Identifier(), Enabled: true, Validate: true));
            return true;
        }

        // MySQL: ALTER CHECK | CONSTRAINT name [NOT] ENFORCED.
        if (IsWord("ALTER") && (IsWord("CHECK", 1) || IsWord("CONSTRAINT", 1)))
        {
            _index += 2;
            var name = Identifier();
            var enforced = !AcceptWord("NOT");
            ExpectWord("ENFORCED");
            actions.Add(new ConstraintStateAction(name, enforced, enforced));
            return true;
        }

        if (!IsWord("DISABLE") && !IsWord("ENABLE"))
        {
            return false;
        }

        var enable = IsWord("ENABLE");
        if (IsWord("TRIGGER", 1))
        {
            _index += 2;
            var all = AcceptWord("ALL");
            var user = !all && AcceptWord("USER");
            actions.Add(new TriggerStateAction(all || user ? null : Identifier(), enable, all && !IsSqlServerFamily));
            return true;
        }

        // Oracle: DISABLE | ENABLE [VALIDATE | NOVALIDATE] CONSTRAINT name.
        var state = IsWord("VALIDATE", 1) || IsWord("NOVALIDATE", 1) ? 2 : 1;
        if (IsWord("CONSTRAINT", state))
        {
            var validate = enable && !IsWord("NOVALIDATE", 1);
            _index += state + 1;
            actions.Add(new ConstraintStateAction(Identifier(), enable, validate));
            _ = AcceptWord("CASCADE");
            return true;
        }

        return false;
    }

    // ---- what follows a constraint ----

    private void ResetTiming() => (_deferrable, _initiallyDeferred, _notValid, _disabled) = (false, false, false, false);

    /// <summary>PostgreSQL and Oracle check a deferrable key later; the others have no such keys and check at once.</summary>
    private KeyTiming Timing =>
        !_deferrable || _compatibility is not (RelationalInMemoryCompatibility.PostgreSql or RelationalInMemoryCompatibility.Oracle
            or RelationalInMemoryCompatibility.CockroachDb)
            ? KeyTiming.Immediate
            : _initiallyDeferred ? KeyTiming.DeferrableDeferred : KeyTiming.DeferrableImmediate;

    /// <summary>How many constraints a table being read has, so that the timing goes to those the next item adds.</summary>
    private (bool Primary, int Indexes, int Checks, int ForeignKeys) Mark(TableParts parts)
    {
        ResetTiming();
        return (parts.PrimaryKey is not null, parts.Indexes.Count, parts.Checks.Count, parts.ForeignKeys.Count);
    }

    private void ApplyTiming(TableParts parts, (bool Primary, int Indexes, int Checks, int ForeignKeys) before)
    {
        if (!before.Primary && parts.PrimaryKey is not null)
        {
            parts.PrimaryKeyTiming = Timing;
        }

        for (var i = before.Indexes; i < parts.Indexes.Count; i++)
        {
            parts.Indexes[i] = parts.Indexes[i].Unique ? parts.Indexes[i] with { Timing = Timing } : parts.Indexes[i];
        }

        for (var i = before.Checks; i < parts.Checks.Count; i++)
        {
            parts.Checks[i] = parts.Checks[i] with { NotValidated = _notValid || _disabled, Disabled = _disabled };
        }

        for (var i = before.ForeignKeys; i < parts.ForeignKeys.Count; i++)
        {
            parts.ForeignKeys[i] = parts.ForeignKeys[i] with { NotValidated = _notValid || _disabled, Disabled = _disabled };
        }
    }

    /// <summary>The same for the actions that one item of ALTER TABLE added.</summary>
    private void ApplyTiming(List<AlterAction> actions, int first)
    {
        var unchecked_ = _notValid || _noCheck || _disabled;
        for (var i = first; i < actions.Count; i++)
        {
            actions[i] = actions[i] switch
            {
                AddPrimaryKeyAction key when _deferrable => key with { Timing = Timing },
                AddUniqueAction unique when _deferrable => unique with { Index = unique.Index with { Timing = Timing } },
                AddCheckAction check when unchecked_ => new AddCheckAction(check.Check with { NotValidated = true, Disabled = _disabled }),
                AddForeignKeyAction key when unchecked_ => new AddForeignKeyAction(key.Key with { NotValidated = true, Disabled = _disabled }),
                var other => other,
            };
        }
    }
}
