using System.Collections.Generic;

namespace TelemetryMonitor
{
    internal sealed partial class HistoryStorage
    {
        internal object TestPostgresConnection(HistoryStorageConfiguration settings)
        {
            settings.Validate();
            return new{ok=true,server=ReadPostgresConnectionInfo(settings)};
        }

        private Dictionary<string,string> ReadPostgresConnectionInfo(HistoryStorageConfiguration settings)
        {
            using(var database=new HistoryPostgresClient(root,settings))
                return database.Query("SELECT version() AS version,current_database() AS database,current_user AS username,has_database_privilege(current_database(),'CREATE') AS can_create,pg_catalog.to_regclass('td_history_compact.writer_checkpoint') IS NOT NULL AS schema_ready")[0];
        }
    }
}
