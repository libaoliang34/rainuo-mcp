using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SqlServerMcp.Tools;

[McpServerToolType]
public static class SqlServerMcpTools
{
    private const string SqlFileGuidance = "Prefer sqlFile (write to a local .sql file and iterate via small edits) for SQL over ~60 lines / 3 KB or any SQL run more than once; use inline sql only for short one-off queries.";
    private const string TemplateHelp = "Raw SQL fragments for numeric (0 or {0}) or case-sensitive named keys (include the colon, e.g. :PageIndex). Named keys skip literals, quoted identifiers and comments. Final SQL is guarded. Use parameters for data where supported.";
    private const string SessionHelp = "Set SESSION_CONTEXT for this call only, e.g. { \"curr.company.pt_id\": 1 }. Up to 20 keys (1-128 chars). Values: null, string (up to 4000 chars), number or boolean.";

    [McpServerTool(ReadOnly = true), Description("Test the SQL Server connection and return server, database, login, and database user.")]
    public static Task<CallToolResult> TestConnection(
        SqlServerToolService service,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.TestConnectionAsync(cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return distinct mcpServerVersion and SQL Server product version/edition, config/runtime health, database permissions, server-level DMV SQL permissions, MCP policy, final blockers, and safely quoted administrator SQL suggestions that are never executed.")]
    public static Task<CallToolResult> HealthCheck(
        SqlServerToolService service,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.HealthCheckAsync(cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Discover tables, views, procedures, functions, and triggers by modification date, object name, schema, columns, or MS_Description. Use before overview/definition tools when the exact object is unknown.")]
    public static Task<CallToolResult> FindObjects(
        SqlServerToolService service,
        [Description("Keyword text. Space-separated terms are matched independently.")] string? keyword = null,
        [Description("Object types to include: table, view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Maximum objects to return.")] int? limit = null,
        [Description("Opaque pagination cursor returned by a previous find_objects call.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Inclusive ISO 8601 date or timestamp. Supply keyword or modifiedSince. Unzoned values use server time.")] string? modifiedSince = null,
        [Description("relevance (default with keyword), modify_date (newest first, default without keyword), or name.")] string? sortBy = null)
    {
        return service.FindObjectsAsync(keyword, objectTypes, limit, cursor, cancellationToken, database, modifiedSince, sortBy);
    }

    [McpServerTool(ReadOnly = true), Description("Resolve an object name, report whether it exists, and rank similar tables, views, procedures, and functions including vwp_/vwt_/vwpr_/vwtr_ physical-name mappings.")]
    public static Task<CallToolResult> ResolveObject(
        SqlServerToolService service,
        [Description("Object name, optionally schema-qualified such as dbo.puRequest.")] string name,
        [Description("Optional schema when name is not schema-qualified.")] string? schema = null,
        [Description("Object types to include: table, view, procedure, function, trigger.")] string[]? objectTypes = null,
        [Description("Maximum candidates to return.")] int? limit = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ResolveObjectAsync(name, schema, objectTypes, limit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Describe a SQL Server table or view with compact, shape, write_contract, keys, performance, or full presets and explicit include overrides. Unknown requested column names do not fail the call; inspect columnSelection.missing and the returned matches.")]
    public static Task<CallToolResult> DescribeTable(
        SqlServerToolService service,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Preset: compact (alias summary, one string per column), shape (default), write_contract, keys, performance, or full.")] string? mode = null,
        [Description("Optional column names to return. Existing names are returned even when other requested names are missing; see columnSelection in the response.")] string[]? columns = null,
        [Description("Override whether index metadata is included.")] bool? includeIndexes = null,
        [Description("Override whether primary key, unique, default, and check constraints are included.")] bool? includeConstraints = null,
        [Description("Override whether outgoing and incoming foreign keys are included.")] bool? includeForeignKeys = null,
        [Description("Override whether per-column default metadata is included.")] bool? includeDefaults = null,
        [Description("Override whether object and column descriptions are included.")] bool? includeDescriptions = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Case-insensitive substring, or whole-name wildcard pattern with * or %. Intersects columns.")] string? columnPattern = null,
        [Description("Include trigger metadata and events. Defaults to true only in full mode.")] bool? includeTriggers = null)
    {
        return service.DescribeTableAsync(
            schema,
            name,
            mode,
            columns,
            includeIndexes,
            includeConstraints,
            includeForeignKeys,
            includeDefaults,
            includeDescriptions,
            cancellationToken,
            database,
            columnPattern,
            includeTriggers);
    }

    [McpServerTool(ReadOnly = true), Description("Object card for a known table, view, procedure, function, or trigger: metadata, dates, storage estimate, columns, indexes, constraints, foreign keys, triggers, and optional dependencies.")]
    public static Task<CallToolResult> GetObjectOverview(
        SqlServerToolService service,
        [Description("Object name (optionally schema-qualified, e.g. dbo.ObjName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Include table/view column metadata.")] bool includeColumns = true,
        [Description("Include table/view index metadata.")] bool includeIndexes = true,
        [Description("Include incoming/outgoing dependency metadata.")] bool includeDependencies = true,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetObjectOverviewAsync(schema, name, includeColumns, includeIndexes, includeDependencies, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Find tables and views that contain a column name.")]
    public static Task<CallToolResult> FindColumn(
        SqlServerToolService service,
        [Description("Column name or search text.")] string column,
        [Description("When true, match the exact column name; otherwise use LIKE.")] bool exact = true,
        [Description("Maximum rows to return.")] int? limit = null,
        [Description("Opaque pagination cursor returned by a previous find_column call.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.FindColumnAsync(column, exact, limit, cursor, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Profile one column with NULL/empty counts, length statistics and distribution, values at the declared limit, optional format checks, and bounded samples.")]
    public static Task<CallToolResult> ProfileColumn(
        SqlServerToolService service,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Column name.")] string column,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional format check: json, numeric, or csv.")] string? expectedFormat = null,
        [Description("Maximum sample values to return, from 0 to 20.")] int sampleLimit = 5,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ProfileColumnAsync(schema, name, column, expectedFormat, sampleLimit, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return index metadata for a table or view.")]
    public static Task<CallToolResult> GetIndexes(
        SqlServerToolService service,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetIndexesAsync(schema, name, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return primary key, unique, default, and check constraints for a table or view.")]
    public static Task<CallToolResult> GetConstraints(
        SqlServerToolService service,
        [Description("Table or view name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetConstraintsAsync(schema, name, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Return outgoing and incoming foreign keys for a table.")]
    public static Task<CallToolResult> GetForeignKeys(
        SqlServerToolService service,
        [Description("Table name (optionally schema-qualified, e.g. dbo.TableName).")] string name,
        [Description("Schema name, defaults to dbo.")] string schema = "dbo",
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.GetForeignKeysAsync(schema, name, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Statically validate a T-SQL module script without execution or writes. Defaults to summary output. Legacy readyToDeploy remains an alias of staticValidationPassed; conservative deploymentReady stays false until the target is compared (or confirmed missing).")]
    public static Task<CallToolResult> ValidateTsqlScript(
        SqlServerToolService service,
        [Description("T-SQL script text to validate. The script is never executed.")] string script,
        [Description("Optional source label used in the response.")] string? sourceName = null,
        [Description("Output detail: summary (default) or full. Full preserves resolved references, temp tables, table variables, and target parameters.")] string? detailLevel = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ValidateTsqlScriptAsync(script, sourceName, detailLevel, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Run one guarded read-only SELECT or WITH CTE query with optional named parameters. Use describe_query_result first when only result shape is needed. " + SqlFileGuidance)]
    public static Task<CallToolResult> RunReadonlyQuery(
        SqlServerToolService service,
        [Description("Single read-only SELECT or WITH CTE query.")] string? sql = null,
        [Description("Optional named SQL parameters, for example { \"id\": 123, \"name\": \"abc\" }. Use @id and @name in SQL.")] Dictionary<string, object?>? parameters = null,
        [Description("Maximum rows to return; capped by server config.")] int? maxRows = null,
        [Description("Opaque pagination cursor returned by a previous run_readonly_query call. The query should have deterministic ORDER BY for stable pages.")] string? cursor = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Absolute local SQL file path (up to 4 MiB). Supply exactly one of sql or sqlFile.")] string? sqlFile = null,
        [Description("Command timeout in seconds, from 1 to limits.maxCommandTimeoutSeconds. Defaults to limits.commandTimeoutSeconds.")] int? timeoutSeconds = null,
        [Description("Include SQL type, nullability, length, precision and scale in columns.")] bool includeColumnTypes = false,
        [Description("objects (default) uses column keys. compact returns arrays in column ordinal order.")] string? rowFormat = null,
        [Description(TemplateHelp)] Dictionary<string, object?>? templateValues = null,
        [Description(SessionHelp)] Dictionary<string, object?>? sessionContext = null)
    {
        return service.RunReadonlyQueryAsync(sql, parameters, maxRows, cursor, cancellationToken, database, sqlFile, timeoutSeconds, includeColumnTypes, rowFormat, templateValues, sessionContext);
    }

    [McpServerTool(ReadOnly = true), Description("Run a guarded diagnostic batch with IF/BEGIN..END, safe SET options, local variables, local #temp writes, TRUNCATE TABLE #temp and DROP TABLE #temp, and SELECT result sets. Permanent writes, EXEC and explicit transactions are rejected. The transaction is always rolled back. " + SqlFileGuidance)]
    public static Task<CallToolResult> RunReadonlyBatch(
        SqlServerToolService service,
        [Description("Guarded diagnostic batch with at least one SELECT result set. Business-table writes, EXEC, dynamic SQL, DDL beyond local #temp creation, indexing and cleanup, explicit transactions, sequence advancement, and cross-database violations are rejected.")] string? sql = null,
        [Description("Optional named SQL parameters.")] Dictionary<string, object?>? parameters = null,
        [Description("Maximum rows from each result set.")] int? maxRows = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Absolute local SQL file path (up to 4 MiB). Supply exactly one of sql or sqlFile.")] string? sqlFile = null,
        [Description("Command timeout in seconds, from 1 to limits.maxCommandTimeoutSeconds. Defaults to limits.commandTimeoutSeconds.")] int? timeoutSeconds = null,
        [Description("Include SQL type, nullability, length, precision and scale in columns.")] bool includeColumnTypes = false,
        [Description("objects (default) uses column keys. compact returns arrays in column ordinal order.")] string? rowFormat = null,
        [Description(TemplateHelp)] Dictionary<string, object?>? templateValues = null,
        [Description(SessionHelp)] Dictionary<string, object?>? sessionContext = null)
    {
        return service.RunReadonlyBatchAsync(sql, parameters, maxRows, cancellationToken, database, sqlFile, timeoutSeconds, includeColumnTypes, rowFormat, templateValues, sessionContext);
    }

    [McpServerTool(ReadOnly = true), Description("Read exactly one text or binary LOB selected by one guarded read-only query. Hashes the complete value and returns a bounded resumable chunk without MaxTextLength truncation; check hasMore=false (nextCursor=null) for end-of-LOB (partial=true only indicates the returned chunk is a subset of the full value, including the final chunk when offset > 0). Optional offset jumps directly to a 0-based position; optional searchTerms scan the complete text value; optional ReportString inspection validates Base64/GZip/UTF-8/XML bytes.")]
    public static Task<CallToolResult> ReadLob(
        SqlServerToolService service,
        [Description("Single guarded SELECT that must return exactly one row and one LOB column.")] string sql,
        [Description("Optional named SQL parameters for the unique key predicate.")] Dictionary<string, object?>? parameters = null,
        [Description("Chunk size in characters for text or bytes for binary; capped by limits.maxLobChunkSize.")] int? chunkSize = null,
        [Description("Opaque cursor from the prior read_lob call. It binds SQL, parameters, kind, lengths, and an exact source identity (UTF-16LE code units for text, raw bytes for binary); source changes require restarting from the first chunk.")] string? cursor = null,
        [Description("Optional 0-based start offset (UTF-16 characters for text LOBs, bytes for binary LOBs) for random-access slicing, e.g. jumping directly to CHARINDEX or searchTerms match positions. Mutually exclusive with cursor.")] long? offset = null,
        [Description("When true, treat the text value as Base64 + GZip + UTF-8 XML and return byte-preserving container metadata.")] bool inspectBase64GzipXml = false,
        [Description("Optional XML element local name that must occur exactly once.")] string? targetElementName = null,
        [Description("Optional attribute local name used with targetElementName.")] string? targetAttributeName = null,
        [Description("Optional exact attribute value used with targetAttributeName.")] string? targetAttributeValue = null,
        [Description("Optional literal terms to search across the complete text LOB using ordinal case-insensitive matching. Up to 10 distinct terms of at most 512 UTF-16 code units; whitespace is literal, null/empty entries ignored, counts non-overlapping per term. Unsupported for non-null binary LOBs; null values have no search result. Repeat on cursor calls to search the whole current value.")] string[]? searchTerms = null,
        [Description("UTF-16 context units before/after each match, default 160, clamped to 0..500. Original unredacted snippets have zero-based, end-exclusive offsets and a shared response byte budget.")] int? searchContextCharacters = null,
        [Description("Maximum returned matches per search term. Defaults to 10, clamped to 1..20; byte budget may return fewer contexts, with exact total counts and search.truncated=true.")] int? maxMatchesPerTerm = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.ReadLobAsync(
            sql,
            parameters,
            chunkSize,
            cursor,
            offset,
            inspectBase64GzipXml,
            targetElementName,
            targetAttributeName,
            targetAttributeValue,
            searchTerms,
            searchContextCharacters,
            maxMatchesPerTerm,
            cancellationToken,
            database);
    }

    [McpServerTool(ReadOnly = true), Description("Describe the result columns for one guarded read-only SELECT or WITH CTE query without executing it, optionally applying explicit UI SQL template replacements first. " + SqlFileGuidance)]
    public static Task<CallToolResult> DescribeQueryResult(
        SqlServerToolService service,
        [Description("Single read-only SELECT or WITH CTE query to describe.")] string? sql = null,
        [Description("Optional named SQL parameters used to infer parameter definitions.")] Dictionary<string, object?>? parameters = null,
        [Description(TemplateHelp)] Dictionary<string, object?>? templateValues = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Absolute local SQL file path (up to 4 MiB). Supply exactly one of sql or sqlFile.")] string? sqlFile = null,
        [Description(SessionHelp)] Dictionary<string, object?>? sessionContext = null)
    {
        return service.DescribeQueryResultAsync(sql, parameters, templateValues, cancellationToken, database, sqlFile, sessionContext);
    }

    [McpServerTool(ReadOnly = true), Description("Return only the compact estimated execution-plan summary for a guarded read-only SELECT or WITH CTE query. " + SqlFileGuidance)]
    public static Task<CallToolResult> ExplainQueryPlanSummary(
        SqlServerToolService service,
        [Description("Single read-only SELECT or WITH CTE query to explain.")] string? sql = null,
        [Description("Optional target database from allowedDatabases.")] string? database = null,
        CancellationToken cancellationToken = default,
        [Description("Absolute local SQL file path (up to 4 MiB). Supply exactly one of sql or sqlFile.")] string? sqlFile = null,
        [Description("Command timeout in seconds, from 1 to limits.maxCommandTimeoutSeconds. Defaults to limits.commandTimeoutSeconds.")] int? timeoutSeconds = null,
        [Description(TemplateHelp)] Dictionary<string, object?>? templateValues = null,
        [Description(SessionHelp)] Dictionary<string, object?>? sessionContext = null)
    {
        return service.ExplainQueryPlanSummaryAsync(sql, cancellationToken, database, sqlFile, timeoutSeconds, templateValues, sessionContext);
    }

    [McpServerTool(ReadOnly = true), Description("Run independent metadata lookups in parallel with per-request parameters. Supported operations: resolve_object, describe_table, get_indexes, find_column, get_module_definition, compare_module_to_file, compare_table_to_file, and verify_config_patch_file.")]
    public static Task<CallToolResult> BatchMetadata(
        SqlServerToolService service,
        [Description("Independent metadata requests; each item returns its own success or error result.")] MetadataBatchRequest[] requests,
        [Description("Optional default target database from allowedDatabases for items that do not specify database.")] string? database = null,
        CancellationToken cancellationToken = default)
    {
        return service.BatchMetadataAsync(requests, cancellationToken, database);
    }

    [McpServerTool(ReadOnly = true), Description("Clear cached Credential Manager values, SQL connection pools, and metadata snapshots. The next DB request will reload them.")]
    public static Task<CallToolResult> ReloadConnection(
        SqlServerToolService service,
        CancellationToken cancellationToken)
    {
        return service.ReloadConnectionAsync(cancellationToken);
    }
}

public sealed record DeploymentModuleInput(
    string Name,
    string FilePath,
    string Schema = "dbo",
    string? Database = null);

public sealed record DeploymentTableInput(
    string Name,
    string FilePath,
    string Schema = "dbo",
    bool IncludeDescriptions = false,
    string? Database = null);

public sealed record DeploymentConfigPatchInput(string FilePath, string? Profile = null, string? Database = null);

public sealed record GuardedReportPatchTarget(
    string Schema,
    string Table,
    string KeyColumn,
    string KeyValue,
    string KeySqlType,
    string ReportColumn,
    string ReportColumnSqlType);

public sealed record MetadataBatchRequest(
    string Operation,
    string? Schema = null,
    string? Name = null,
    string? Column = null,
    string? FilePath = null,
    string? Mode = null,
    string? Profile = null,
    string[]? Columns = null,
    bool? IncludeIndexes = null,
    bool? IncludeConstraints = null,
    bool? IncludeForeignKeys = null,
    bool? IncludeDefaults = null,
    bool? IncludeDescriptions = null,
    bool? IncludeValues = null,
    string[]? ObjectTypes = null,
    bool? Exact = null,
    int? Limit = null,
    string? Cursor = null,
    string? Keyword = null,
    string[]? Keywords = null,
    int? StartLine = null,
    int? EndLine = null,
    int? ContextLines = null,
    int? BeforeLines = null,
    int? AfterLines = null,
    int? MaxMatches = null,
    int? Occurrence = null,
    bool? CollapseOverlaps = null,
    bool? IncludeLineNumbers = null,
    string? DiffMode = null,
    int? MaxHunks = null,
    int? MaxDiffLinesPerSide = null,
    bool? IncludeDetails = null,
    int? MaxTotalTokens = null,
    string[]? Fields = null,
    string? Database = null,
    string? ColumnPattern = null,
    bool? IncludeTriggers = null,
    bool Outline = false);
