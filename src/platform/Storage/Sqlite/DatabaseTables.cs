namespace NexusPipeline.Platform.Storage.Sqlite;

internal static class DatabaseTables
{
    private static readonly IReadOnlyDictionary<string, DatabaseDomain> Owners = new Dictionary<string, DatabaseDomain>(StringComparer.Ordinal)
    {
        ["plugin_work_runs"] = DatabaseDomain.Runtime,
        ["schedule_state"] = DatabaseDomain.Runtime,
        ["startup_queue"] = DatabaseDomain.Runtime,
        ["operations"] = DatabaseDomain.Runtime,
        ["operation_journals"] = DatabaseDomain.Runtime,
        ["operation_state_versions"] = DatabaseDomain.Runtime,
        ["journal_writers"] = DatabaseDomain.Runtime,
        ["journal_writer_jobs"] = DatabaseDomain.Runtime,
        ["journal_effect_gates"] = DatabaseDomain.Runtime,
        ["journal_writer_job_roots"] = DatabaseDomain.Runtime,
        ["journal_writer_job_closures"] = DatabaseDomain.Runtime,
        ["journal_resources"] = DatabaseDomain.Runtime,
        ["journal_resource_claims"] = DatabaseDomain.Runtime,
        ["file_effects"] = DatabaseDomain.Runtime,
        ["resource_isolations"] = DatabaseDomain.Runtime,
        ["recovery_index_state"] = DatabaseDomain.Runtime,
        ["automation_catalog_state"] = DatabaseDomain.Automation,
        ["automation_run_days_state"] = DatabaseDomain.Automation,
        ["binding_history_successes"] = DatabaseDomain.Records,
        ["automation_mutations"] = DatabaseDomain.Automation,
        ["automation_assets"] = DatabaseDomain.Automation,
        ["settings_snapshots"] = DatabaseDomain.System,
        ["settings_extensions"] = DatabaseDomain.System,
        ["settings_current"] = DatabaseDomain.System,
        ["secret_payloads"] = DatabaseDomain.System,
        ["secrets"] = DatabaseDomain.System,
        ["secret_retirements"] = DatabaseDomain.System,
        ["run_records"] = DatabaseDomain.Records,
        ["script_run_records"] = DatabaseDomain.Records,
        ["account_run_records"] = DatabaseDomain.Records,
        ["attempt_receipts"] = DatabaseDomain.Records,
        ["file_payload_catalog"] = DatabaseDomain.Content,
        ["runtime_payloads"] = DatabaseDomain.Content,
        ["record_assets"] = DatabaseDomain.Records,
        ["startup_registration_current"] = DatabaseDomain.System,
        ["config_profiles"] = DatabaseDomain.Configuration,
        ["active_backups"] = DatabaseDomain.Configuration,
        ["active_backup_items"] = DatabaseDomain.Configuration,
        ["configuration_run_sessions"] = DatabaseDomain.Configuration,
        ["configuration_run_resources"] = DatabaseDomain.Configuration,
        ["pending_retries"] = DatabaseDomain.Runtime,
        ["completion_actions"] = DatabaseDomain.Runtime,
        ["notification_deliveries"] = DatabaseDomain.Notifications,
        ["notification_test_results"] = DatabaseDomain.Notifications,
        ["extension_catalog_acceptances"] = DatabaseDomain.Extensions,
        ["extensions"] = DatabaseDomain.Extensions,
        ["trusted_update_feeds"] = DatabaseDomain.System,
        ["operation_state_children"] = DatabaseDomain.Runtime,
        ["extension_documents"] = DatabaseDomain.Extensions,
        ["extension_images"] = DatabaseDomain.Extensions,
        ["secret_document_publications"] = DatabaseDomain.System,
        ["account_history"] = DatabaseDomain.Records,
        ["history_runs"] = DatabaseDomain.Records,
        ["history_steps"] = DatabaseDomain.Records,
        ["run_images"] = DatabaseDomain.Records,
        ["run_log_files"] = DatabaseDomain.Records,
    };

    internal static DatabaseDomain Domain(string table) => Owners.GetValueOrDefault(table,
        table.StartsWith("notification_", StringComparison.Ordinal) ? DatabaseDomain.Notifications :
        table.StartsWith("secret_", StringComparison.Ordinal) ? DatabaseDomain.System : DatabaseDomain.Runtime);

    internal static string Name(string table) => Owners.ContainsKey(table) ? "main." + table :
        throw new IOException("database_table_unknown");
}
