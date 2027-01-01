using SonnetDB.Sql;
using SonnetDB.Sql.Ast;
using Xunit;

namespace SonnetDB.Core.Tests.Sql;

public class SqlParserTests
{
    // ── CREATE MEASUREMENT ────────────────────────────────────────────────

    [Fact]
    public void Parse_CreateMeasurement_WithTagsAndFields_ReturnsAst()
    {
        var stmt = (CreateMeasurementStatement)SqlParser.Parse(
            "CREATE MEASUREMENT cpu (host TAG, region TAG STRING, value FIELD FLOAT, ok FIELD BOOL)");

        Assert.Equal("cpu", stmt.Name);
        Assert.Equal(4, stmt.Columns.Count);
        Assert.Equal(new ColumnDefinition("host", ColumnKind.Tag, SqlDataType.String), stmt.Columns[0]);
        Assert.Equal(new ColumnDefinition("region", ColumnKind.Tag, SqlDataType.String), stmt.Columns[1]);
        Assert.Equal(new ColumnDefinition("value", ColumnKind.Field, SqlDataType.Float64), stmt.Columns[2]);
        Assert.Equal(new ColumnDefinition("ok", ColumnKind.Field, SqlDataType.Boolean), stmt.Columns[3]);
    }

    [Fact]
    public void Parse_CreateFullTextIndex_WithTokenizer_ReturnsAst()
    {
        var stmt = Assert.IsType<CreateFullTextIndexStatement>(SqlParser.Parse(
            "CREATE FULLTEXT INDEX IF NOT EXISTS ft_docs ON device_docs (document, '$.message') USING cjk"));

        Assert.Equal("ft_docs", stmt.IndexName);
        Assert.Equal("device_docs", stmt.CollectionName);
        Assert.Equal(new[] { "document", "$.message" }, stmt.Fields);
        Assert.Equal("cjk", stmt.Tokenizer);
        Assert.True(stmt.IfNotExists);
    }

    [Fact]
    public void Parse_CreateTableIndex_IfNotExistsWithQuotedIdentifiers_ReturnsAst()
    {
        var stmt = Assert.IsType<CreateTableIndexStatement>(SqlParser.Parse(
            "CREATE INDEX IF NOT EXISTS \"IX_Devices_Name\" ON \"Devices\" (\"Name\")"));

        Assert.Equal("IX_Devices_Name", stmt.IndexName);
        Assert.Equal("Devices", stmt.TableName);
        Assert.Equal(new[] { "Name" }, stmt.Columns);
        Assert.True(stmt.IfNotExists);
    }

    [Fact]
    public void Parse_CreateViewFromTokens_PreservesIdentifierQuotingInDefinition()
    {
        const string sql = "CREATE VIEW sample AS SELECT Amount, \"Ex\"\"act\" FROM Devices";
        var parser = new SqlParser(SqlLexer.Tokenize(sql));

        var statement = Assert.IsType<CreateViewStatement>(parser.ParseStatement());

        Assert.Equal("SELECT Amount , \"Ex\"\"act\" FROM Devices", statement.DefinitionSql);
        Assert.IsType<SelectStatement>(SqlParser.Parse(statement.DefinitionSql));
    }

    [Fact]
    public void Parse_CreateTable_TracksQuotedNameColumnAndKeyReferences()
    {
        var statement = Assert.IsType<CreateTableStatement>(SqlParser.Parse(
            "CREATE TABLE \"Device\" (\"Id\" INT, Amount INT, PRIMARY KEY (\"Id\"), " +
            "FOREIGN KEY (Amount) REFERENCES \"Parent\" (\"Id\"))"));

        Assert.True(statement.NameIsQuoted);
        Assert.True(statement.Columns[0].NameIsQuoted);
        Assert.False(statement.Columns[1].NameIsQuoted);
        Assert.Equal([true], statement.PrimaryKeyColumnIsQuoted);
        var foreignKey = Assert.Single(statement.ForeignKeyClauses);
        Assert.Equal([false], foreignKey.ColumnIsQuoted);
        Assert.True(foreignKey.PrincipalTableIsQuoted);
        Assert.Equal([true], foreignKey.PrincipalColumnIsQuoted);
    }

    [Fact]
    public void Parse_SelectJoinAndDml_TrackQuotedIdentifierReferences()
    {
        var select = Assert.IsType<SelectStatement>(SqlParser.Parse(
            "SELECT \"D\".Amount AS \"Total\" FROM \"Device\" AS \"D\" " +
            "JOIN Parent p ON \"D\".\"Id\" = p.id"));
        Assert.True(select.MeasurementIsQuoted);
        Assert.True(select.TableAliasIsQuoted);
        Assert.True(select.Projections[0].AliasIsQuoted);
        var projected = Assert.IsType<IdentifierExpression>(select.Projections[0].Expression);
        Assert.False(projected.IsQuoted);
        Assert.True(projected.QualifierIsQuoted);
        var join = Assert.Single(select.Joins!);
        Assert.False(join.TableNameIsQuoted);
        Assert.False(join.AliasIsQuoted);
        var on = Assert.IsType<BinaryExpression>(join.On);
        var joinColumn = Assert.IsType<IdentifierExpression>(on.Left);
        Assert.True(joinColumn.IsQuoted);
        Assert.True(joinColumn.QualifierIsQuoted);

        var insert = Assert.IsType<InsertStatement>(SqlParser.Parse(
            "INSERT INTO \"Device\" (\"Id\", Amount) VALUES (1, 2)"));
        Assert.True(insert.MeasurementIsQuoted);
        Assert.Equal([true, false], insert.ColumnIsQuoted);

        var update = Assert.IsType<UpdateStatement>(SqlParser.Parse(
            "UPDATE \"Device\" AS \"D\" SET \"Amount\" = 3 WHERE \"D\".\"Id\" = 1"));
        Assert.True(update.TableNameIsQuoted);
        Assert.True(update.TableAliasIsQuoted);
        Assert.True(Assert.Single(update.Assignments).ColumnNameIsQuoted);

        Assert.True(Assert.IsType<DeleteStatement>(SqlParser.Parse(
            "DELETE FROM \"Device\" WHERE \"Id\" = 1")).MeasurementIsQuoted);
        Assert.True(Assert.IsType<TruncateTableStatement>(SqlParser.Parse(
            "TRUNCATE TABLE \"Device\"")).TableNameIsQuoted);
        Assert.True(Assert.IsType<DropTableStatement>(SqlParser.Parse(
            "DROP TABLE \"Device\"")).NameIsQuoted);
    }

    [Fact]
    public void Parse_AlterDescribeAndReturning_TrackQuotedIdentifiers()
    {
        var rename = Assert.IsType<AlterTableRenameColumnStatement>(SqlParser.Parse(
            "ALTER TABLE \"Device\" RENAME COLUMN \"OldName\" TO NewName"));
        Assert.Equal("NewName", rename.NewColumnName);
        Assert.True(rename.TableNameIsQuoted);
        Assert.True(rename.OldColumnNameIsQuoted);
        Assert.False(rename.NewColumnNameIsQuoted);

        Assert.True(Assert.IsType<DescribeTableStatement>(SqlParser.Parse(
            "DESCRIBE TABLE \"Device\"")).NameIsQuoted);
        Assert.False(Assert.IsType<DescribeMeasurementStatement>(SqlParser.Parse(
            "DESCRIBE MEASUREMENT Device")).NameIsQuoted);

        var insert = Assert.IsType<InsertStatement>(SqlParser.Parse(
            "INSERT INTO \"Device\" (\"Id\") VALUES (1) RETURNING \"Id\", Label"));
        Assert.Equal([true, false], insert.ReturningColumnIsQuoted);
        Assert.Equal(["Id", "Label"], insert.ReturningColumns);

        var update = Assert.IsType<UpdateStatement>(SqlParser.Parse(
            "UPDATE \"Device\" SET Label = 'x' WHERE \"Id\" = 1 RETURNING \"Id\""));
        Assert.Equal([true], update.ReturningColumnIsQuoted);

        var delete = Assert.IsType<DeleteStatement>(SqlParser.Parse(
            "DELETE FROM \"Device\" WHERE \"Id\" = 1 RETURNING Label"));
        Assert.Equal([false], delete.ReturningColumnIsQuoted);
    }

    [Fact]
    public void Parse_CommonTableExpressionAndAliases_PreservesSpellingAndQuoteFlags()
    {
        var statement = Assert.IsType<SelectStatement>(SqlParser.Parse(
            "WITH \"CteName\" (\"OutputName\", MixedOutput) AS " +
            "(SELECT Amount AS MixedAlias, \"ExactColumn\" FROM Devices) " +
            "SELECT \"SourceAlias\".MixedOutput AS \"ExactAlias\" " +
            "FROM \"CteName\" AS \"SourceAlias\""));

        var cte = Assert.Single(statement.CommonTableExpressions);
        Assert.Equal("CteName", cte.Name);
        Assert.True(cte.NameIsQuoted);
        Assert.Equal(["OutputName", "MixedOutput"], cte.ColumnNames);
        Assert.Equal([true, false], cte.ColumnIsQuoted);
        Assert.Equal("Devices", cte.Query.Measurement);
        Assert.Equal("MixedAlias", cte.Query.Projections[0].Alias);
        Assert.False(cte.Query.Projections[0].AliasIsQuoted);
        Assert.Equal("CteName", statement.Measurement);
        Assert.True(statement.MeasurementIsQuoted);
        Assert.Equal("SourceAlias", statement.TableAlias);
        Assert.True(statement.TableAliasIsQuoted);
        var identifier = Assert.IsType<IdentifierExpression>(Assert.Single(statement.Projections).Expression);
        Assert.Equal("MixedOutput", identifier.Name);
        Assert.False(identifier.IsQuoted);
        Assert.Equal("SourceAlias", identifier.Qualifier);
        Assert.True(identifier.QualifierIsQuoted);
    }

    [Fact]
    public void Parse_QuotedPseudoKeywordAliases_TreatsThemAsNames()
    {
        var statement = Assert.IsType<SelectStatement>(SqlParser.Parse(
            "SELECT Amount \"returning\" FROM Devices \"nowait\""));

        Assert.Equal("returning", Assert.Single(statement.Projections).Alias);
        Assert.True(statement.Projections[0].AliasIsQuoted);
        Assert.Equal("nowait", statement.TableAlias);
        Assert.True(statement.TableAliasIsQuoted);
    }

    [Fact]
    public void Parse_KeywordColumnNames_PreservesDeclaredAndReferencedSpelling()
    {
        var create = Assert.IsType<CreateTableStatement>(SqlParser.Parse(
            "CREATE TABLE Devices (TiMe INT, DoCuMeNt STRING, KeY INT, TaG STRING, FiElD INT)"));
        Assert.Equal(["TiMe", "DoCuMeNt", "KeY", "TaG", "FiElD"],
            create.Columns.Select(static column => column.Name));

        var select = Assert.IsType<SelectStatement>(SqlParser.Parse(
            "SELECT D.TiMe, D.DoCuMeNt, KeY, TaG, FiElD FROM Devices D"));
        Assert.Equal(["TiMe", "DoCuMeNt", "KeY", "TaG", "FiElD"],
            select.Projections.Select(static item => Assert.IsType<IdentifierExpression>(item.Expression).Name));
    }

    [Theory]
    [InlineData("INFORMATION_SCHEMA.TABLES", "INFORMATION_SCHEMA.TABLES", false, false)]
    [InlineData("\"Information_Schema\".tables", "Information_Schema.tables", true, false)]
    [InlineData("information_schema.\"Tables\"", "information_schema.Tables", false, true)]
    public void Parse_QualifiedFromName_PreservesPartSpellingAndQuoteFlags(
        string source, string expected, bool schemaIsQuoted, bool objectIsQuoted)
    {
        var statement = Assert.IsType<SelectStatement>(SqlParser.Parse("SELECT * FROM " + source));

        Assert.Equal(expected, statement.Measurement);
        Assert.Equal(schemaIsQuoted, statement.MeasurementIsQuoted);
        Assert.Equal([schemaIsQuoted, objectIsQuoted], statement.MeasurementNamePartIsQuoted);
    }

    [Fact]
    public void Parse_AlterTableDropConstraint_ReturnsAst()
    {
        var stmt = Assert.IsType<AlterTableDropConstraintStatement>(SqlParser.Parse(
            "ALTER TABLE \"Device\" DROP CONSTRAINT \"FK_Device_AuthorizedKeys_AuthorizedKeyId\""));

        Assert.Equal("Device", stmt.TableName);
        Assert.Equal("FK_Device_AuthorizedKeys_AuthorizedKeyId", stmt.ConstraintName);
        Assert.True(stmt.TableNameIsQuoted);
        Assert.True(stmt.ConstraintNameIsQuoted);
    }

    [Fact]
    public void Parse_QualifiedAlterTableDropConstraint_PreservesSchema()
    {
        var stmt = Assert.IsType<AlterTableDropConstraintStatement>(SqlParser.Parse(
            "ALTER TABLE \"sales\".\"Device\" DROP CONSTRAINT \"pk_Device\""));

        Assert.Equal("Device", stmt.TableName);
        Assert.Equal("sales", stmt.QualifiedName?.SchemaName);
        Assert.Equal("Device", stmt.QualifiedName?.Name);
        Assert.True(stmt.QualifiedName?.HasExplicitSchema);
        Assert.True(stmt.QualifiedName?.SchemaIsQuoted);
        Assert.True(stmt.QualifiedName?.NameIsQuoted);
    }

    [Fact]
    public void Parse_QualifiedAlterTableOtherOperation_IsRejected()
    {
        Assert.Throws<SqlParseException>(() => SqlParser.Parse(
            "ALTER TABLE \"sales\".\"Device\" DROP COLUMN \"Id\""));
    }

    [Fact]
    public void Parse_AlterTableAddForeignKey_ReturnsAst()
    {
        var named = Assert.IsType<AlterTableAddForeignKeyStatement>(SqlParser.Parse(
            "ALTER TABLE \"Device\" ADD CONSTRAINT \"FK_Device_AuthorizedKeys_AuthorizedKeyId\" FOREIGN KEY (\"AuthorizedKeyId\") REFERENCES \"AuthorizedKeys\" (\"Id\")"));

        Assert.Equal("Device", named.TableName);
        Assert.Equal("FK_Device_AuthorizedKeys_AuthorizedKeyId", named.ConstraintName);
        Assert.Equal(new[] { "AuthorizedKeyId" }, named.Columns);
        Assert.Equal("AuthorizedKeys", named.PrincipalTable);
        Assert.Equal(new[] { "Id" }, named.PrincipalColumns);

        var unnamed = Assert.IsType<AlterTableAddForeignKeyStatement>(SqlParser.Parse(
            "ALTER TABLE Device ADD FOREIGN KEY (AuthorizedKeyId) REFERENCES AuthorizedKeys (Id)"));

        Assert.Equal("Device", unnamed.TableName);
        Assert.Null(unnamed.ConstraintName);
        Assert.Equal(new[] { "AuthorizedKeyId" }, unnamed.Columns);
        Assert.Equal(ForeignKeyAction.NoAction, unnamed.OnDelete);
    }

    [Fact]
    public void Parse_CreateTableNamedForeignKey_ReturnsConstraintName()
    {
        var stmt = Assert.IsType<CreateTableStatement>(SqlParser.Parse(
            "CREATE TABLE Device (Id INT, SiteId INT, PRIMARY KEY (Id), CONSTRAINT FK_Device_Site FOREIGN KEY (SiteId) REFERENCES Site (Id) ON DELETE CASCADE)"));

        var foreignKey = Assert.Single(stmt.ForeignKeyClauses);
        Assert.Equal("FK_Device_Site", foreignKey.Name);
        Assert.Equal(["SiteId"], foreignKey.Columns);
        Assert.Equal("Site", foreignKey.PrincipalTable);
        Assert.Equal(["Id"], foreignKey.PrincipalColumns);
        Assert.Equal(ForeignKeyAction.Cascade, foreignKey.OnDelete);
    }

    [Fact]
    public void Parse_CreateAndAlterTableCheckConstraint_ReturnsAst()
    {
        var create = Assert.IsType<CreateTableStatement>(SqlParser.Parse(
            "CREATE TABLE Devices (Id INT, Role STRING, PRIMARY KEY (Id), CONSTRAINT CK_Devices_Role CHECK (Role IN ('Member', 'Owner')))"));
        var createConstraint = Assert.Single(create.CheckConstraintClauses);
        Assert.Equal("CK_Devices_Role", createConstraint.Name);
        Assert.Equal("(\"Role\" IN ('Member', 'Owner'))", createConstraint.ExpressionSql);

        var alter = Assert.IsType<AlterTableAddCheckConstraintStatement>(SqlParser.Parse(
            "ALTER TABLE Devices ADD CONSTRAINT CK_Devices_Role CHECK (Role IN ('Member', 'Owner'))"));
        Assert.Equal("Devices", alter.TableName);
        Assert.Equal("CK_Devices_Role", alter.ConstraintName);
        Assert.Equal("(\"Role\" IN ('Member', 'Owner'))", alter.ExpressionSql);
    }

    [Fact]
    public void Parse_CheckConstraint_IsDistinctFromAndIsNotDistinctFrom_ReturnsComparisonOperators()
    {
        var statement = Assert.IsType<CreateTableStatement>(SqlParser.Parse(
            "CREATE TABLE Devices (Id INT, IsRepaired BOOL, Reason STRING, PRIMARY KEY (Id), "
            + "CHECK (IsRepaired IS DISTINCT FROM FALSE OR Reason IS NOT DISTINCT FROM NULL))"));

        var expression = Assert.IsType<BinaryExpression>(Assert.Single(statement.CheckConstraintClauses).Expression);
        Assert.Equal(SqlBinaryOperator.Or, expression.Operator);
        Assert.Equal(
            SqlBinaryOperator.IsDistinctFrom,
            Assert.IsType<BinaryExpression>(expression.Left).Operator);
        Assert.Equal(
            SqlBinaryOperator.IsNotDistinctFrom,
            Assert.IsType<BinaryExpression>(expression.Right).Operator);
    }

    [Theory]
    [InlineData("ON DELETE CASCADE", ForeignKeyAction.Cascade)]
    [InlineData("ON DELETE SET NULL", ForeignKeyAction.SetNull)]
    [InlineData("ON DELETE NO ACTION", ForeignKeyAction.NoAction)]
    [InlineData("", ForeignKeyAction.NoAction)]
    public void Parse_AlterTableAddForeignKey_OnDeleteAction(string onDeleteClause, ForeignKeyAction expected)
    {
        var stmt = Assert.IsType<AlterTableAddForeignKeyStatement>(SqlParser.Parse(
            $"ALTER TABLE orders ADD FOREIGN KEY (customer_id) REFERENCES customers (id) {onDeleteClause}"));

        Assert.Equal(expected, stmt.OnDelete);
    }

    [Fact]
    public void Parse_AlterTableDropColumnIfExists_ReturnsAst()
    {
        var stmt = Assert.IsType<AlterTableDropColumnStatement>(SqlParser.Parse(
            "ALTER TABLE \"Device\" DROP COLUMN IF EXISTS \"AuthorizedKeyId\""));

        Assert.Equal("Device", stmt.TableName);
        Assert.Equal("AuthorizedKeyId", stmt.ColumnName);
        Assert.True(stmt.IfExists);
    }

    [Theory]
    [InlineData("ALTER TABLE devices ALTER COLUMN reading TYPE FLOAT")]
    [InlineData("ALTER TABLE devices ALTER COLUMN reading SET DATA TYPE FLOAT")]
    public void Parse_AlterTableAlterColumnTypeVariants_ReturnsAst(string sql)
    {
        var stmt = Assert.IsType<AlterTableAlterColumnStatement>(SqlParser.Parse(sql));

        Assert.Equal("devices", stmt.TableName);
        Assert.Equal("reading", stmt.ColumnName);
        Assert.Equal(SqlDataType.Float64, stmt.DataType);
        Assert.Equal(ColumnNullability.Unspecified, stmt.Nullability);
        Assert.Equal(ColumnDefaultAction.Unchanged, stmt.DefaultAction);
        Assert.Null(stmt.DefaultExpression);
    }

    [Theory]
    [InlineData("ALTER TABLE devices ALTER COLUMN reading SET NOT NULL", ColumnNullability.NotNull)]
    [InlineData("ALTER TABLE devices ALTER COLUMN reading DROP NOT NULL", ColumnNullability.Nullable)]
    public void Parse_AlterTableAlterColumnNullabilityVariants_ReturnsAst(
        string sql,
        ColumnNullability expected)
    {
        var stmt = Assert.IsType<AlterTableAlterColumnStatement>(SqlParser.Parse(sql));

        Assert.Null(stmt.DataType);
        Assert.Equal(expected, stmt.Nullability);
        Assert.Equal(ColumnDefaultAction.Unchanged, stmt.DefaultAction);
    }

    [Fact]
    public void Parse_AlterTableAlterColumnSetDropDefault_ReturnsAst()
    {
        var set = Assert.IsType<AlterTableAlterColumnStatement>(SqlParser.Parse(
            "ALTER TABLE devices ALTER COLUMN site SET DEFAULT 'north'"));
        Assert.Equal(ColumnDefaultAction.Set, set.DefaultAction);
        Assert.Equal(LiteralExpression.String("north"), set.DefaultExpression);

        var drop = Assert.IsType<AlterTableAlterColumnStatement>(SqlParser.Parse(
            "ALTER TABLE devices ALTER COLUMN site DROP DEFAULT"));
        Assert.Equal(ColumnDefaultAction.Drop, drop.DefaultAction);
        Assert.Null(drop.DefaultExpression);
    }

    [Fact]
    public void Parse_AlterTableAlterColumnSqlServerForm_ReturnsCombinedAst()
    {
        var stmt = Assert.IsType<AlterTableAlterColumnStatement>(SqlParser.Parse(
            "ALTER TABLE devices ALTER COLUMN reading FLOAT NOT NULL"));

        Assert.Equal(SqlDataType.Float64, stmt.DataType);
        Assert.Equal(ColumnNullability.NotNull, stmt.Nullability);
        Assert.Equal(ColumnDefaultAction.Unchanged, stmt.DefaultAction);
    }

    [Fact]
    public void Parse_AlterTableAlterColumnUsingExpression_ThrowsSqlParseException()
    {
        Assert.Throws<SqlParseException>(() => SqlParser.Parse(
            "ALTER TABLE devices ALTER COLUMN reading TYPE INT USING round(reading)"));
    }

    [Fact]
    public void Parse_ShowDropFullTextIndexes_ReturnsAst()
    {
        var show = Assert.IsType<ShowFullTextIndexesStatement>(
            SqlParser.Parse("SHOW FULLTEXT INDEXES ON device_docs"));
        Assert.Equal("device_docs", show.CollectionName);

        var drop = Assert.IsType<DropFullTextIndexStatement>(
            SqlParser.Parse("DROP FULLTEXT INDEX ft_docs ON device_docs"));
        Assert.Equal("ft_docs", drop.IndexName);
        Assert.Equal("device_docs", drop.CollectionName);
    }

    [Fact]
    public void Parse_MatchWithStarField_ParsesStarArgument()
    {
        var stmt = Assert.IsType<SelectStatement>(SqlParser.Parse(
            "SELECT id FROM device_docs WHERE match(ft_docs, *, 'pump alarm', 5)"));

        var match = Assert.IsType<FunctionCallExpression>(stmt.Where);
        Assert.Equal("match", match.Name);
        Assert.False(match.IsStar);
        Assert.Equal(4, match.Arguments.Count);
        Assert.IsType<StarExpression>(match.Arguments[1]);
    }

    [Fact]
    public void Parse_HybridSearchNamedArguments_ReturnsTvfAst()
    {
        var stmt = Assert.IsType<SelectStatement>(SqlParser.Parse("""
            SELECT id, hybrid_score() AS score
            FROM hybrid_search(source => docs, text => 'pump alarm', vector => [1, 0, 0], k => 5)
            WHERE site = 'north'
            ORDER BY score DESC
            """));

        Assert.Equal("docs", stmt.Measurement);
        var tvf = Assert.IsType<FunctionCallExpression>(stmt.TableValuedFunction);
        Assert.Equal("hybrid_search", tvf.Name);
        Assert.All(tvf.Arguments, arg => Assert.IsType<NamedArgumentExpression>(arg));
        var source = Assert.IsType<NamedArgumentExpression>(tvf.Arguments[0]);
        Assert.Equal("source", source.Name);
        Assert.Equal(new IdentifierExpression("docs"), source.Value);
    }

    [Fact]
    public void Parse_CreateMeasurement_TagWithNonStringType_Throws()
    {
        Assert.Throws<SqlParseException>(() =>
            SqlParser.Parse("CREATE MEASUREMENT m (host TAG INT)"));
    }

    [Fact]
    public void Parse_CreateMeasurement_MissingType_Throws()
    {
        Assert.Throws<SqlParseException>(() =>
            SqlParser.Parse("CREATE MEASUREMENT m (value FIELD)"));
    }

    [Fact]
    public void Parse_CreateMeasurement_NullabilityModifiers_ReturnsAst()
    {
        var stmt = (CreateMeasurementStatement)SqlParser.Parse(
            "CREATE MEASUREMENT cpu (host TAG NULL, usage FIELD FLOAT NOT NULL, label FIELD STRING)");

        Assert.Equal(ColumnNullability.Nullable, stmt.Columns[0].Nullability);
        Assert.Equal(ColumnNullability.NotNull, stmt.Columns[1].Nullability);
        Assert.Equal(ColumnNullability.Unspecified, stmt.Columns[2].Nullability);
        Assert.Null(stmt.Columns[0].DefaultExpression);
    }

    [Fact]
    public void Parse_CreateMeasurement_DefaultModifier_PreservesAst()
    {
        var stmt = (CreateMeasurementStatement)SqlParser.Parse(
            "CREATE MEASUREMENT cpu (host TAG DEFAULT 'local', usage FIELD FLOAT DEFAULT 0.5)");

        var hostDefault = Assert.IsType<LiteralExpression>(stmt.Columns[0].DefaultExpression);
        Assert.Equal(LiteralExpression.String("local"), hostDefault);

        var usageDefault = Assert.IsType<LiteralExpression>(stmt.Columns[1].DefaultExpression);
        Assert.Equal(LiteralExpression.Float(0.5) with { NumericText = "0.5" }, usageDefault);
    }

    [Fact]
    public void Parse_CreateMeasurement_DuplicateNullability_Throws()
    {
        Assert.Throws<SqlParseException>(() =>
            SqlParser.Parse("CREATE MEASUREMENT m (value FIELD FLOAT NULL NOT NULL)"));
    }

    // ── INSERT ────────────────────────────────────────────────────────────

    [Fact]
    public void Parse_Insert_SingleRow_ReturnsAst()
    {
        var stmt = (InsertStatement)SqlParser.Parse(
            "INSERT INTO cpu (host, value, ts) VALUES ('node-1', 1.5, 1700000000000)");

        Assert.Equal("cpu", stmt.Measurement);
        Assert.Equal(new[] { "host", "value", "ts" }, stmt.Columns);
        Assert.Single(stmt.Rows);
        var row = stmt.Rows[0];
        Assert.Equal(LiteralExpression.String("node-1"), row[0]);
        Assert.Equal(LiteralExpression.Float(1.5) with { NumericText = "1.5" }, row[1]);
        Assert.Equal(LiteralExpression.Integer(1_700_000_000_000L), row[2]);
    }

    [Fact]
    public void Parse_Insert_ColumnRoleHints_PreservesRoles()
    {
        var statement = Assert.IsType<InsertStatement>(SqlParser.Parse(
            "INSERT INTO cpu (time, host TAG, message FIELD, usage) VALUES (1, 'server', 'ok', 0.5)"));

        Assert.Equal(["time", "host", "message", "usage"], statement.Columns);
        Assert.Equal([null, ColumnKind.Tag, ColumnKind.Field, null], statement.ColumnRoleHints);
    }

    [Fact]
    public void Parse_Insert_TimeRoleHint_Throws()
    {
        Assert.Throws<SqlParseException>(() =>
            SqlParser.Parse("INSERT INTO cpu (time TAG, usage) VALUES (1, 0.5)"));
    }

    [Fact]
    public void Parse_Insert_QuotedTimeFieldRoleHint_PreservesExactFieldName()
    {
        var statement = Assert.IsType<InsertStatement>(SqlParser.Parse(
            "INSERT INTO Cpu (time, \"Time\" FIELD) VALUES (1, 2)"));

        Assert.Equal(["time", "Time"], statement.Columns);
        Assert.Equal([false, true], statement.ColumnIsQuoted);
        Assert.Equal([null, ColumnKind.Field], statement.ColumnRoleHints);
    }

    [Fact]
    public void Parse_Insert_MultipleRows_ReturnsAllRows()
    {
        var stmt = (InsertStatement)SqlParser.Parse(
            "INSERT INTO cpu (host, value) VALUES ('a', 1), ('b', 2), ('c', 3)");
        Assert.Equal(3, stmt.Rows.Count);
        Assert.Equal(LiteralExpression.String("c"), stmt.Rows[2][0]);
        Assert.Equal(LiteralExpression.Integer(3), stmt.Rows[2][1]);
    }

    [Fact]
    public void Parse_Insert_RowArityMismatch_Throws()
    {
        Assert.Throws<SqlParseException>(() =>
            SqlParser.Parse("INSERT INTO cpu (host, value) VALUES ('a')"));
    }

    [Fact]
    public void Parse_Insert_BooleanAndNullLiteralsSupported()
    {
        var stmt = (InsertStatement)SqlParser.Parse(
            "INSERT INTO m (a, b) VALUES (TRUE, NULL)");
        Assert.Equal(LiteralExpression.Bool(true), stmt.Rows[0][0]);
        Assert.Equal(LiteralExpression.Null(), stmt.Rows[0][1]);
    }

    [Fact]
    public void Parse_Insert_DefaultValuesAndMixedDefaultMarkers_ReturnAst()
    {
        var mixed = Assert.IsType<InsertStatement>(SqlParser.Parse(
            "INSERT INTO devices (id, label) VALUES (1, DEFAULT), (2, 'manual'), (3, DEFAULT)"));

        Assert.False(mixed.IsDefaultValues);
        Assert.IsType<DefaultValueExpression>(mixed.Rows[0][1]);
        Assert.Equal(LiteralExpression.String("manual"), mixed.Rows[1][1]);
        Assert.IsType<DefaultValueExpression>(mixed.Rows[2][1]);

        var allDefaults = Assert.IsType<InsertStatement>(
            SqlParser.Parse("INSERT INTO devices DEFAULT VALUES"));
        Assert.True(allDefaults.IsDefaultValues);
        Assert.Empty(allDefaults.Columns);
        Assert.Single(allDefaults.Rows);
        Assert.Empty(allDefaults.Rows[0]);
    }

    [Fact]
    public void Parse_Update_DefaultMarker_ReturnsAst()
    {
        var statement = Assert.IsType<UpdateStatement>(
            SqlParser.Parse("UPDATE devices SET label = DEFAULT WHERE id = 1"));

        Assert.IsType<DefaultValueExpression>(Assert.Single(statement.Assignments).Value);
    }

    /// <summary>
    /// 验证 UPDATE 目标表别名和限定列会完整进入 AST。
    /// </summary>
    [Fact]
    public void Parse_Update_WithTargetAlias_ReturnsQualifiedAst()
    {
        var statement = Assert.IsType<UpdateStatement>(SqlParser.Parse(
            "UPDATE \"DataStorage\" AS \"d\" SET \"Value_Boolean\" = @active WHERE \"d\".\"Catalog\" = @catalog"));

        Assert.Equal("DataStorage", statement.TableName);
        Assert.Equal("d", statement.TableAlias);
        Assert.IsType<ParameterExpression>(Assert.Single(statement.Assignments).Value);
        var predicate = Assert.IsType<BinaryExpression>(statement.Where);
        var column = Assert.IsType<IdentifierExpression>(predicate.Left);
        Assert.Equal("Catalog", column.Name);
        Assert.Equal("d", column.Qualifier);
    }

    [Theory]
    [InlineData("INSERT INTO devices (id) VALUES (DEFAULT + 1)")]
    [InlineData("UPDATE devices SET id = DEFAULT + 1 WHERE id = 1")]
    public void Parse_DmlDefaultInsideExpression_Throws(string sql)
    {
        Assert.Throws<SqlParseException>(() => SqlParser.Parse(sql));
    }

    // ── SELECT ────────────────────────────────────────────────────────────

    [Fact]
    public void Parse_Select_Star_FromOnly()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT * FROM cpu");
        Assert.Equal("cpu", stmt.Measurement);
        Assert.Single(stmt.Projections);
        Assert.IsType<StarExpression>(stmt.Projections[0].Expression);
        Assert.Null(stmt.Projections[0].Alias);
        Assert.Null(stmt.Where);
        Assert.Empty(stmt.GroupBy);
        Assert.False(stmt.Distinct);
    }

    [Fact]
    public void Parse_SelectDistinct_SetsFlagAndParsesColumn()
    {
        // #219 Q11：DISTINCT 是关键字，不再被误解析为列别名。
        var stmt = (SelectStatement)SqlParser.Parse("SELECT DISTINCT region FROM cpu");
        Assert.True(stmt.Distinct);
        Assert.Single(stmt.Projections);
        var id = Assert.IsType<IdentifierExpression>(stmt.Projections[0].Expression);
        Assert.Equal("region", id.Name);
        Assert.Null(stmt.Projections[0].Alias);
    }

    [Fact]
    public void Parse_SelectUnionWithCompoundOrderAndPagination_StoresBranchesAndTail()
    {
        var stmt = Assert.IsType<SelectStatement>(SqlParser.Parse(
            "SELECT user_id FROM direct_roles UNION SELECT user_id FROM team_roles ORDER BY user_id LIMIT 5"));

        var union = Assert.Single(stmt.UnionStatements);
        Assert.Equal("direct_roles", stmt.Measurement);
        Assert.Equal("team_roles", union.Measurement);
        Assert.Empty(union.OrderByList);
        var orderBy = Assert.Single(stmt.OrderByList);
        Assert.Equal("user_id", Assert.IsType<IdentifierExpression>(orderBy.Expression).Name);
        Assert.Equal(5, stmt.Pagination?.Fetch);
    }

    [Fact]
    public void Parse_Select_AllowsDoubleSlashCommentInsideStatement()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT // note\r\n* FROM cpu");
        Assert.Equal("cpu", stmt.Measurement);
        Assert.Single(stmt.Projections);
        Assert.IsType<StarExpression>(stmt.Projections[0].Expression);
    }

    [Fact]
    public void Parse_Select_AggregateAndAlias()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT count(*) AS c, avg(value) v FROM cpu");
        Assert.Equal(2, stmt.Projections.Count);

        var first = (FunctionCallExpression)stmt.Projections[0].Expression;
        Assert.Equal("count", first.Name);
        Assert.True(first.IsStar);
        Assert.Equal("c", stmt.Projections[0].Alias);

        var second = (FunctionCallExpression)stmt.Projections[1].Expression;
        Assert.Equal("avg", second.Name);
        Assert.False(second.IsStar);
        Assert.Single(second.Arguments);
        Assert.Equal(new IdentifierExpression("value"), second.Arguments[0]);
        Assert.Equal("v", stmt.Projections[1].Alias);
    }

    [Fact]
    public void Parse_Select_CountOne_ParsesLiteralArgument()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT count(1) FROM cpu");

        var fn = Assert.IsType<FunctionCallExpression>(stmt.Projections[0].Expression);
        Assert.Equal("count", fn.Name);
        Assert.False(fn.IsStar);
        Assert.Equal(LiteralExpression.Integer(1), Assert.Single(fn.Arguments));
    }

    [Fact]
    public void Parse_Select_LiteralProjection_ParsesExpression()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT 1 AS ok FROM cpu LIMIT 1");

        Assert.Equal(LiteralExpression.Integer(1), stmt.Projections[0].Expression);
        Assert.Equal("ok", stmt.Projections[0].Alias);
        Assert.NotNull(stmt.Pagination);
        Assert.Equal(1, stmt.Pagination!.Fetch);
    }

    [Fact]
    public void Parse_Select_ScalarFunctionCall_ParsesArguments()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT abs(value), round(value, 2), sqrt(value), log(value), coalesce(label, 'n/a') FROM cpu");

        Assert.Equal(5, stmt.Projections.Count);
        Assert.Equal("abs", Assert.IsType<FunctionCallExpression>(stmt.Projections[0].Expression).Name);
        Assert.Equal("round", Assert.IsType<FunctionCallExpression>(stmt.Projections[1].Expression).Name);
        Assert.Equal("sqrt", Assert.IsType<FunctionCallExpression>(stmt.Projections[2].Expression).Name);
        Assert.Equal("log", Assert.IsType<FunctionCallExpression>(stmt.Projections[3].Expression).Name);
        var coalesce = Assert.IsType<FunctionCallExpression>(stmt.Projections[4].Expression);
        Assert.Equal("coalesce", coalesce.Name);
        Assert.Equal(LiteralExpression.String("n/a"), coalesce.Arguments[1]);
    }

    [Fact]
    public void Parse_Select_GroupByGenericExpression_PreservesAst()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT avg(value) FROM cpu GROUP BY time(1m)");

        Assert.Single(stmt.GroupBy);
        var fn = Assert.IsType<FunctionCallExpression>(stmt.GroupBy[0]);
        Assert.Equal("time", fn.Name);
        Assert.Equal(new DurationLiteralExpression(60_000L), fn.Arguments[0]);
    }

    [Fact]
    public void Parse_Select_WherePrecedence_AndBeforeOr()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT * FROM cpu WHERE host = 'a' AND value > 10 OR ok = TRUE");

        var or = Assert.IsType<BinaryExpression>(stmt.Where);
        Assert.Equal(SqlBinaryOperator.Or, or.Operator);

        var and = Assert.IsType<BinaryExpression>(or.Left);
        Assert.Equal(SqlBinaryOperator.And, and.Operator);

        var hostEq = Assert.IsType<BinaryExpression>(and.Left);
        Assert.Equal(SqlBinaryOperator.Equal, hostEq.Operator);
        Assert.Equal(new IdentifierExpression("host"), hostEq.Left);
        Assert.Equal(LiteralExpression.String("a"), hostEq.Right);

        var valueGt = Assert.IsType<BinaryExpression>(and.Right);
        Assert.Equal(SqlBinaryOperator.GreaterThan, valueGt.Operator);

        var okEq = Assert.IsType<BinaryExpression>(or.Right);
        Assert.Equal(SqlBinaryOperator.Equal, okEq.Operator);
        Assert.Equal(LiteralExpression.Bool(true), okEq.Right);
    }

    [Fact]
    public void Parse_Select_BitwisePrecedenceAndParentheses_ReturnsAst()
    {
        var statement = Assert.IsType<SelectStatement>(SqlParser.Parse(
            "SELECT 1 | 2 & 4 AS value, (1 | 2) & 4 AS grouped"));

        var value = Assert.IsType<BinaryExpression>(statement.Projections[0].Expression);
        Assert.Equal(SqlBinaryOperator.BitwiseOr, value.Operator);
        Assert.Equal(SqlBinaryOperator.BitwiseAnd, Assert.IsType<BinaryExpression>(value.Right).Operator);

        var grouped = Assert.IsType<BinaryExpression>(statement.Projections[1].Expression);
        Assert.Equal(SqlBinaryOperator.BitwiseAnd, grouped.Operator);
        Assert.Equal(SqlBinaryOperator.BitwiseOr, Assert.IsType<BinaryExpression>(grouped.Left).Operator);
    }

    [Fact]
    public void Parse_Select_NotOperator()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT * FROM cpu WHERE NOT ok = TRUE");
        var notExpr = Assert.IsType<UnaryExpression>(stmt.Where);
        Assert.Equal(SqlUnaryOperator.Not, notExpr.Operator);
        Assert.IsType<BinaryExpression>(notExpr.Operand);
    }

    [Fact]
    public void Parse_Select_IsNullAndInPredicates_ReturnAst()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT p.Id FROM Produces AS p WHERE NOT (p.Deleted) AND p.ProduceToken IS NOT NULL AND p.Id IN (SELECT d.ProduceId FROM Device AS d)");

        var and = Assert.IsType<BinaryExpression>(stmt.Where);
        var inExpression = Assert.IsType<InExpression>(and.Right);
        Assert.False(inExpression.Negated);
        Assert.NotNull(inExpression.Subquery);

        var leftAnd = Assert.IsType<BinaryExpression>(and.Left);
        var isNotNull = Assert.IsType<IsNullExpression>(leftAnd.Right);
        Assert.True(isNotNull.Negated);
        var tokenRef = Assert.IsType<IdentifierExpression>(isNotNull.Operand);
        Assert.Equal("ProduceToken", tokenRef.Name);
    }

    [Fact]
    public void Parse_Select_ParenthesesOverridePrecedence()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT * FROM cpu WHERE (host = 'a' OR host = 'b') AND value > 0");
        var and = Assert.IsType<BinaryExpression>(stmt.Where);
        Assert.Equal(SqlBinaryOperator.And, and.Operator);
        var or = Assert.IsType<BinaryExpression>(and.Left);
        Assert.Equal(SqlBinaryOperator.Or, or.Operator);
    }

    [Fact]
    public void Parse_Select_GroupByTime_ParsesBucketSize()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT avg(v) FROM cpu WHERE time >= 1000 AND time < 2000 GROUP BY time(1m)");
        Assert.NotEmpty(stmt.GroupBy);
        var groupBy = Assert.IsType<FunctionCallExpression>(stmt.GroupBy[0]);
        Assert.Equal("time", groupBy.Name);
        Assert.Single(groupBy.Arguments);
        Assert.Equal(new DurationLiteralExpression(60_000L), groupBy.Arguments[0]);
    }

    [Fact]
    public void Parse_Select_GroupByTime_ZeroDuration_Throws()
    {
        Assert.Throws<SqlParseException>(() =>
            SqlParser.Parse("SELECT avg(v) FROM cpu GROUP BY time(0ms)"));
    }

    [Fact]
    public void Parse_Select_Limit_WithOptionalOffset_ParsesPagination()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT * FROM cpu LIMIT 10 OFFSET 5");

        Assert.NotNull(stmt.Pagination);
        Assert.Equal(5, stmt.Pagination!.Offset);
        Assert.Equal(10, stmt.Pagination.Fetch);
    }

    [Fact]
    public void Parse_Select_FromAliasWithQualifiedColumns_ReturnsAst()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT c.time, c.\"usage\" FROM cpu AS c WHERE c.host = 'h1' ORDER BY c.time DESC LIMIT 2");

        Assert.Equal("cpu", stmt.Measurement);
        Assert.Equal("c", stmt.TableAlias);

        var time = Assert.IsType<IdentifierExpression>(stmt.Projections[0].Expression);
        Assert.Equal("time", time.Name);
        Assert.Equal("c", time.Qualifier);

        var usage = Assert.IsType<IdentifierExpression>(stmt.Projections[1].Expression);
        Assert.Equal("usage", usage.Name);
        Assert.Equal("c", usage.Qualifier);

        var where = Assert.IsType<BinaryExpression>(stmt.Where);
        var host = Assert.IsType<IdentifierExpression>(where.Left);
        Assert.Equal("host", host.Name);
        Assert.Equal("c", host.Qualifier);

        var orderBy = Assert.IsType<IdentifierExpression>(stmt.OrderBy!.Expression);
        Assert.Equal("time", orderBy.Name);
        Assert.Equal("c", orderBy.Qualifier);
        Assert.Equal(SortDirection.Descending, stmt.OrderBy.Direction);
    }

    [Fact]
    public void Parse_Select_FromAliasWithoutAs_ParsesAlias()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT c.time FROM cpu c");

        Assert.Equal("c", stmt.TableAlias);
        var time = Assert.IsType<IdentifierExpression>(stmt.Projections[0].Expression);
        Assert.Equal("time", time.Name);
        Assert.Equal("c", time.Qualifier);
    }

    [Fact]
    public void Parse_Select_JoinMeasurementWithTable_ReturnsJoinAst()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT t.time, d.name FROM temperature AS t INNER JOIN devices d ON t.device_id = d.id WHERE d.tenant = 'tenant-1'");

        Assert.Equal("temperature", stmt.Measurement);
        Assert.Equal("t", stmt.TableAlias);

        Assert.NotNull(stmt.Join);
        Assert.Equal("devices", stmt.Join!.TableName);
        Assert.Equal("d", stmt.Join.Alias);

        var on = Assert.IsType<BinaryExpression>(stmt.Join.On);
        Assert.Equal(SqlBinaryOperator.Equal, on.Operator);
        Assert.Equal(new IdentifierExpression("device_id", "t"), on.Left);
        Assert.Equal(new IdentifierExpression("id", "d"), on.Right);
    }

    [Fact]
    public void Parse_Select_HybridSearchJoinDimensionTable_ReturnsTvfJoinAst()
    {
        var stmt = (SelectStatement)SqlParser.Parse("""
            SELECT measurement.time, d.site
            FROM hybrid_search(source => incidents, documents => knowledge, vector => [1, 0, 0],
                               measurement_join_tag => device_id, document_join_path => '$.device_id')
            JOIN devices d ON measurement.device_id = d.id
            WHERE d.tenant = 'tenant-1'
            """);

        Assert.Equal("incidents", stmt.Measurement);
        Assert.NotNull(stmt.TableValuedFunction);
        Assert.NotNull(stmt.Join);
        Assert.Equal("devices", stmt.Join!.TableName);
        Assert.Equal("d", stmt.Join.Alias);
    }

    [Fact]
    public void Parse_Select_OrderByTimeDesc_ParsesOrderByBeforePagination()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT time, usage FROM cpu ORDER BY time DESC LIMIT 2");

        Assert.NotNull(stmt.OrderBy);
        var id = Assert.IsType<IdentifierExpression>(stmt.OrderBy!.Expression);
        Assert.Equal("time", id.Name);
        Assert.Equal(SortDirection.Descending, stmt.OrderBy.Direction);
        Assert.NotNull(stmt.Pagination);
        Assert.Equal(2, stmt.Pagination!.Fetch);
    }

    [Fact]
    public void Parse_Select_OrderByUnsupportedColumn_Throws()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT time, usage FROM cpu ORDER BY usage DESC");

        var orderBy = Assert.IsType<IdentifierExpression>(stmt.OrderBy!.Expression);
        Assert.Equal("usage", orderBy.Name);
        Assert.Equal(SortDirection.Descending, stmt.OrderBy.Direction);
    }

    [Fact]
    public void Parse_Select_OrderByMultipleColumns_ParsesCompleteList()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT id, tenant FROM devices ORDER BY tenant ASC, id DESC LIMIT 10");

        Assert.Equal(2, stmt.OrderByList.Count);
        var tenant = Assert.IsType<IdentifierExpression>(stmt.OrderByList[0].Expression);
        Assert.Equal("tenant", tenant.Name);
        Assert.Equal(SortDirection.Ascending, stmt.OrderByList[0].Direction);
        var id = Assert.IsType<IdentifierExpression>(stmt.OrderByList[1].Expression);
        Assert.Equal("id", id.Name);
        Assert.Equal(SortDirection.Descending, stmt.OrderByList[1].Direction);
        Assert.Same(stmt.OrderBy, stmt.OrderByList[0]);
        Assert.Equal(10, stmt.Pagination!.Fetch);
    }

    [Fact]
    public void Parse_Select_OffsetFetch_ParsesPagination()
    {
        var stmt = (SelectStatement)SqlParser.Parse(
            "SELECT * FROM cpu OFFSET 7 ROWS FETCH NEXT 3 ROWS ONLY");

        Assert.NotNull(stmt.Pagination);
        Assert.Equal(7, stmt.Pagination!.Offset);
        Assert.Equal(3, stmt.Pagination.Fetch);
    }

    [Fact]
    public void Parse_Select_OffsetOnly_ParsesPaginationWithoutFetch()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT * FROM cpu OFFSET 4");

        Assert.NotNull(stmt.Pagination);
        Assert.Equal(4, stmt.Pagination!.Offset);
        Assert.Null(stmt.Pagination.Fetch);
    }

    [Fact]
    public void Parse_Select_FetchWithoutOffset_UsesZeroOffset()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT * FROM cpu FETCH FIRST 2 ROWS ONLY");

        Assert.NotNull(stmt.Pagination);
        Assert.Equal(0, stmt.Pagination!.Offset);
        Assert.Equal(2, stmt.Pagination.Fetch);
    }

    [Fact]
    public void Parse_Select_FetchMissingOnly_Throws()
    {
        Assert.Throws<SqlParseException>(() =>
            SqlParser.Parse("SELECT * FROM cpu OFFSET 1 ROW FETCH NEXT 2 ROWS"));
    }

    [Fact]
    public void Parse_Select_NegativeNumberInWhere()
    {
        var stmt = (SelectStatement)SqlParser.Parse("SELECT * FROM cpu WHERE value > -1.5");
        var binary = Assert.IsType<BinaryExpression>(stmt.Where);
        var negate = Assert.IsType<UnaryExpression>(binary.Right);
        Assert.Equal(SqlUnaryOperator.Negate, negate.Operator);
        Assert.Equal(LiteralExpression.Float(1.5) with { NumericText = "1.5" }, negate.Operand);
    }

    [Fact]
    public void Parse_Select_NotEqualOperators()
    {
        var stmt1 = (SelectStatement)SqlParser.Parse("SELECT * FROM cpu WHERE host != 'a'");
        var stmt2 = (SelectStatement)SqlParser.Parse("SELECT * FROM cpu WHERE host <> 'a'");
        var b1 = Assert.IsType<BinaryExpression>(stmt1.Where);
        var b2 = Assert.IsType<BinaryExpression>(stmt2.Where);
        Assert.Equal(SqlBinaryOperator.NotEqual, b1.Operator);
        Assert.Equal(SqlBinaryOperator.NotEqual, b2.Operator);
    }

    // ── DELETE ────────────────────────────────────────────────────────────

    [Fact]
    public void Parse_Delete_WithTimeRange()
    {
        var stmt = (DeleteStatement)SqlParser.Parse(
            "DELETE FROM cpu WHERE time >= 100 AND time < 200");
        Assert.Equal("cpu", stmt.Measurement);
        var and = Assert.IsType<BinaryExpression>(stmt.Where);
        Assert.Equal(SqlBinaryOperator.And, and.Operator);
    }

    [Fact]
    public void Parse_Delete_RequiresWhere()
    {
        Assert.Throws<SqlParseException>(() => SqlParser.Parse("DELETE FROM cpu"));
    }

    // ── 综合 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Parse_AllowsTrailingSemicolon()
    {
        var stmt = SqlParser.Parse("SELECT * FROM cpu;");
        Assert.IsType<SelectStatement>(stmt);
    }

    [Fact]
    public void Parse_TrailingGarbage_Throws()
    {
        Assert.Throws<SqlParseException>(() => SqlParser.Parse("SELECT * FROM cpu alias garbage"));
    }

    [Fact]
    public void Parse_Select_JoinSyntax_RequiresOn()
    {
        Assert.Throws<SqlParseException>(() => SqlParser.Parse("SELECT * FROM cpu c JOIN memory"));
    }

    [Fact]
    public void Parse_UnknownStatement_Throws()
    {
        Assert.Throws<SqlParseException>(() => SqlParser.Parse("UPSERT cpu SET value = 1"));
    }

    [Fact]
    public void Parse_UnknownTableType_DiagnosticListsAllRelationalTemporalTypes()
    {
        var exception = Assert.Throws<SqlParseException>(() => SqlParser.Parse(
            "CREATE TABLE events (occurred DATETIME3)"));

        Assert.Contains("DATETIME2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("DATETIMEOFFSET", exception.Message, StringComparison.Ordinal);
        Assert.Contains("DURATION", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_UnknownCastType_DiagnosticListsAllTemporalTargets()
    {
        var exception = Assert.Throws<SqlParseException>(() => SqlParser.Parse(
            "SELECT CAST(value AS DATETIME3) FROM events"));

        Assert.Contains("DATETIME2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("DATETIMEOFFSET", exception.Message, StringComparison.Ordinal);
        Assert.Contains("DURATION", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_CreateTable_RecognizesAllDocumentedTemporalTypes()
    {
        var statement = Assert.IsType<CreateTableStatement>(SqlParser.Parse(
            "CREATE TABLE events (legacy DATETIME, precise DATETIME2, "
            + "offset_value DATETIMEOFFSET, clock TIME, elapsed DURATION)"));

        Assert.Equal(
            [SqlDataType.DateTime, SqlDataType.DateTime2, SqlDataType.DateTimeOffset,
                SqlDataType.Time, SqlDataType.Duration],
            statement.Columns.Select(static column => column.DataType));
    }

    [Fact]
    public void ParseScript_MultipleStatements_AreReturnedInOrder()
    {
        var stmts = SqlParser.ParseScript(
            "CREATE MEASUREMENT m (h TAG, v FIELD FLOAT); INSERT INTO m (h, v) VALUES ('a', 1); SELECT * FROM m");
        Assert.Equal(3, stmts.Count);
        Assert.IsType<CreateMeasurementStatement>(stmts[0]);
        Assert.IsType<InsertStatement>(stmts[1]);
        Assert.IsType<SelectStatement>(stmts[2]);
    }

    // ── 递归深度上限（防 StackOverflow 崩进程）─────────────────────────────

    [Fact]
    public void Parse_DeeplyNestedParentheses_ThrowsInsteadOfStackOverflow()
    {
        var where = new string('(', 5000) + "1 = 1" + new string(')', 5000);
        Assert.Throws<SqlParseException>(() => SqlParser.Parse($"SELECT * FROM cpu WHERE {where}"));
    }

    [Fact]
    public void Parse_DeepNotChain_ThrowsInsteadOfStackOverflow()
    {
        var where = string.Concat(Enumerable.Repeat("NOT ", 5000)) + "ok";
        Assert.Throws<SqlParseException>(() => SqlParser.Parse($"SELECT * FROM cpu WHERE {where}"));
    }

    [Fact]
    public void Parse_DeepUnaryMinusChain_ThrowsInsteadOfStackOverflow()
    {
        var expr = new string('-', 5000) + "1";
        Assert.Throws<SqlParseException>(() => SqlParser.Parse($"SELECT * FROM cpu WHERE value > {expr}"));
    }

    [Fact]
    public void Parse_ModeratelyNestedExpression_StillParses()
    {
        // 远低于上限（200）的合法嵌套必须正常解析，不能误伤。
        var where = new string('(', 50) + "value > 1" + new string(')', 50);
        var stmt = (SelectStatement)SqlParser.Parse($"SELECT * FROM cpu WHERE {where}");
        Assert.NotNull(stmt.Where);
    }

    [Fact]
    public void Parse_LongFlatAndChain_StillParses()
    {
        // 扁平 AND 链走 while 循环而非递归，长链不应触发深度上限。
        var predicates = string.Join(" AND ", Enumerable.Range(0, 500).Select(i => $"v{i} = {i}"));
        var stmt = (SelectStatement)SqlParser.Parse($"SELECT * FROM cpu WHERE {predicates}");
        Assert.NotNull(stmt.Where);
    }
}
