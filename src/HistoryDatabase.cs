namespace TelemetryMonitor
{
    internal sealed partial class HistoryStorage
    {
        internal object TestPostgresConnection(HistoryStorageConfiguration settings)
        {
            settings.Validate();
            using(var database=new HistoryPostgresClient(root,settings))
            {
                var rows=database.Query("SELECT version() AS version,current_database() AS database,current_user AS username,has_database_privilege(current_database(),'CREATE') AS can_create,pg_catalog.to_regclass('td_history_compact.writer_checkpoint') IS NOT NULL AS schema_ready");
                return new{ok=true,server=rows[0]};
            }
        }
    }
}
