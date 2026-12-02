namespace TelemetryMonitor
{
    internal sealed partial class HistoryStorage
    {
        internal object TestLegacyConnection(HistoryStorageConfiguration settings)
        {
            settings.Validate();
            using(var database=new HistoryPostgresClient(root,settings))
            {
                var rows=database.Query("SELECT version() AS version,current_database() AS database");
                return new{ok=true,server=rows[0]};
            }
        }
    }
}
