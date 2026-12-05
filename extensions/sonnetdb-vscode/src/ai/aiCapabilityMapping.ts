import { spawnSync } from 'node:child_process';
import * as vscode from 'vscode';
import { SonnetDbClient } from '../core/sonnetdbClient';
import type { SonnetDbConnectionProfile, SqlResultSet } from '../core/types';

export interface AiIntegrationStatus {
  readonly codexCli: boolean;
  readonly claudeCodeCli: boolean;
  readonly githubCopilot: boolean;
  readonly githubCopilotChat: boolean;
}

export interface AiCapabilityMapping {
  readonly status: AiIntegrationStatus;
  readonly mcpUrl: string;
  readonly capabilities: readonly string[];
}

const Capabilities = [
  'list_databases',
  'list_measurements',
  'get_measurement_schema',
  'sample_measurement',
  'query_sql (read-only)',
  'explain_sql',
  'list_tables',
  'list_documents',
  'find_documents',
  'list_keyspaces',
  'scan_kv',
  'list_vector_indexes',
  'search_vector',
  'list_fulltext_indexes',
  'search_fulltext',
  'analyze_fulltext',
  'list_mq_topics',
  'browse_mq',
  'list_object_buckets',
  'list_objects',
  'graph_beta_query',
  'write tools require explicit user authorization and matching grants',
] as const;

export function detectAiIntegrations(): AiIntegrationStatus {
  return {
    codexCli: commandExists('codex'),
    claudeCodeCli: commandExists('claude'),
    githubCopilot: Boolean(vscode.extensions.getExtension('GitHub.copilot')),
    githubCopilotChat: Boolean(vscode.extensions.getExtension('GitHub.copilot-chat')),
  };
}

export function createAiCapabilityMapping(profile: SonnetDbConnectionProfile, database: string): AiCapabilityMapping {
  const endpoint = new URL(profile.baseUrl);
  endpoint.pathname = `${endpoint.pathname.replace(/\/+$/u, '')}/mcp/${encodeURIComponent(database)}`;
  endpoint.search = '';
  endpoint.hash = '';
  return {
    status: detectAiIntegrations(),
    mcpUrl: endpoint.toString(),
    capabilities: Capabilities,
  };
}

export function renderAiCapabilityReport(mapping: AiCapabilityMapping): string {
  const status = mapping.status;
  const config = JSON.stringify({
    mcpServers: {
      sonnetdb: {
        type: 'streamableHttp',
        url: mapping.mcpUrl,
        headers: { Authorization: 'Bearer ${SONNETDB_TOKEN}' },
      },
    },
  }, null, 2);
  return `# SonnetDB AI capability mapping

Detected integrations

- Codex CLI: ${status.codexCli ? 'installed' : 'not detected'}
- Claude Code CLI: ${status.claudeCodeCli ? 'installed' : 'not detected'}
- GitHub Copilot extension: ${status.githubCopilot ? 'installed' : 'not detected'}
- GitHub Copilot Chat extension: ${status.githubCopilotChat ? 'installed' : 'not detected'}

MCP endpoint

\`${mapping.mcpUrl}\`

The token stays in the client configuration. Keep \`SONNETDB_TOKEN\` out of prompts, source files, logs, and URLs. Use a database-scoped token with the smallest required grant.

MCP configuration

\`\`\`json
${config}
\`\`\`

Mapped SonnetDB capabilities

${mapping.capabilities.map((capability) => `- ${capability}`).join('\n')}

GitHub Copilot in this VS Code host also receives the read-only \`sonnetdb_query_sql\` language-model tool when the installed VS Code API supports language model tools. Codex CLI and Claude Code use the same MCP endpoint and capability contract.
`;
}

export function registerSonnetDbLanguageModelTool(
  context: vscode.ExtensionContext,
  getActiveProfile: () => SonnetDbConnectionProfile | undefined,
  createClient: (profile: SonnetDbConnectionProfile) => Promise<SonnetDbClient>,
): void {
  if (!vscode.lm?.registerTool) return;
  const disposable = vscode.lm.registerTool<QueryInput>('sonnetdb_query_sql', {
    invoke: async (options, _token) => {
      const input = options.input;
      const profile = getActiveProfile();
      const database = input.database?.trim() || profile?.defaultDatabase;
      if (!profile || !database) return toolText({ error: 'Select an active SonnetDB database first.' });
      if (!isReadOnlySql(input.sql)) return toolText({ error: 'sonnetdb_query_sql accepts read-only SQL only.' });
      try {
        const result = await (await createClient(profile)).executeSql(database, input.sql);
        return toolText(limitResult(result, input.maxRows));
      } catch (error) {
        return toolText({ error: error instanceof Error ? error.message : String(error) });
      }
    },
    prepareInvocation: (options) => ({ invocationMessage: `Querying SonnetDB${options.input.database ? ` / ${options.input.database}` : ''}` }),
  });
  context.subscriptions.push(disposable);
}

interface QueryInput {
  sql: string;
  database?: string;
  maxRows?: number;
}

function limitResult(result: SqlResultSet, requested: number | undefined): Record<string, unknown> {
  const maxRows = Number.isSafeInteger(requested) ? Math.min(1000, Math.max(1, requested!)) : 1000;
  const rows = result.rows.slice(0, maxRows);
  return {
    columns: result.columns,
    rows,
    truncated: rows.length < result.rows.length,
    end: result.end,
    error: result.error,
  };
}

function toolText(value: unknown): vscode.LanguageModelToolResult {
  return new vscode.LanguageModelToolResult([
    new vscode.LanguageModelTextPart(JSON.stringify(value)),
  ]);
}

function isReadOnlySql(sql: string): boolean {
  const normalized = sql.trim().replace(/^\(+/u, '').toLowerCase();
  if (!/^(select|show|describe|desc|explain|with)\b/u.test(normalized)) return false;
  return !/\b(insert|update|delete|drop|alter|create|grant|revoke|truncate|vacuum|maintenance|write)\b/u.test(normalized);
}

function commandExists(command: string): boolean {
  const result = spawnSync('where.exe', [command], { stdio: 'ignore', timeout: 3000, windowsHide: true });
  return result.status === 0;
}
