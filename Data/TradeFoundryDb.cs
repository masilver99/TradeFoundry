using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using TradeFoundry.Core;

namespace TradeFoundry.Data;

/// <summary>
/// The phase 1 persistence boundary.  SQLite is intentionally kept behind this
/// class so a later PostgreSQL provider can be introduced without changing the
/// import and page models.
/// </summary>
public sealed partial class TradeFoundryDb
{
    private const string DerivedFillSource = "Derived fills";
    private const string CompressedPayloadPrefix = "gz1:";
    private const string BarRawPayloadsRemovedMarker = "raw_bar_payloads_removed_v1";
    private const string RawPayloadsCompressedMarker = "raw_payloads_compressed_v1";
    private const string SierraPriceRepairMarker = "sierra_price_repair_completed_v1";
    private const string JournalColumns = "id, name, execution_context, labels, description_lexical_state_json, timezone, currency, grouping_policy, starting_equity, import_watch_directory, created_utc, import_watch_file, import_watch_file_enabled";
    private const string ImportColumns = "id, journal_id, file_name, source_application, source_type, imported_utc, total_rows, new_rows, duplicate_rows, status, message";
    private const string EffectiveExchangeFeesSql = "COALESCE(r.exchange_fees, t.exchange_fees)";
    private const string EffectiveNfaFeesSql = "COALESCE(r.nfa_fees, t.nfa_fees)";
    private const string EffectiveClearingFeesSql = "COALESCE(r.clearing_fees, t.clearing_fees)";
    private const string EffectiveComponentFeesSql = "ROUND(COALESCE(CAST(r.exchange_fees AS REAL), CAST(t.exchange_fees AS REAL), 0) + COALESCE(CAST(r.nfa_fees AS REAL), CAST(t.nfa_fees AS REAL), 0) + COALESCE(CAST(r.clearing_fees AS REAL), CAST(t.clearing_fees AS REAL), 0), 8)";
    private const string EffectiveFeesSql = "CASE WHEN r.all_in_commission IS NOT NULL THEN CAST(r.all_in_commission AS REAL) WHEN r.exchange_fees IS NOT NULL OR r.nfa_fees IS NOT NULL OR r.clearing_fees IS NOT NULL OR CAST(t.exchange_fees AS REAL) <> 0 OR CAST(t.nfa_fees AS REAL) <> 0 OR CAST(t.clearing_fees AS REAL) <> 0 THEN " + EffectiveComponentFeesSql + " ELSE CAST(t.fees AS REAL) END";
    private const string EffectiveFeesTextSql = "CASE WHEN r.all_in_commission IS NOT NULL THEN r.all_in_commission WHEN r.exchange_fees IS NOT NULL OR r.nfa_fees IS NOT NULL OR r.clearing_fees IS NOT NULL OR CAST(t.exchange_fees AS REAL) <> 0 OR CAST(t.nfa_fees AS REAL) <> 0 OR CAST(t.clearing_fees AS REAL) <> 0 THEN CAST(" + EffectiveComponentFeesSql + " AS TEXT) ELSE t.fees END";
    private const string EffectiveNetPnlSql = $"ROUND(CAST(t.gross_pnl AS REAL) - ({EffectiveFeesSql}), 8)";
    private const string EffectiveNetPnlTextSql = $"CAST(ROUND(CAST(t.gross_pnl AS REAL) - ({EffectiveFeesSql}), 8) AS TEXT)";
    private const string TradeFrom = "trades t LEFT JOIN trade_review_annotations r ON r.journal_id = t.journal_id AND r.review_key = t.review_key";
    private const string TradeColumns = "t.id, t.journal_id, t.import_batch_id, t.source_type, t.source_key, t.grouping_policy, t.sequence, t.symbol, t.account, t.direction, t.entry_utc, t.exit_utc, t.entry_price, t.exit_price, t.quantity, t.closed_quantity, t.gross_points, t.average_points, t.gross_pnl, " + EffectiveExchangeFeesSql + " AS exchange_fees, " + EffectiveNfaFeesSql + " AS nfa_fees, " + EffectiveClearingFeesSql + " AS clearing_fees, " + EffectiveFeesTextSql + " AS fees, " + EffectiveNetPnlTextSql + " AS net_pnl, t.mae_points, t.mfe_points, t.point_value, t.tick_size, t.initial_stop_price, t.initial_target_price, t.initial_risk_points, t.initial_risk_currency, t.r_multiple, t.exit_type, t.entry_order_price, t.exit_order_price, t.entry_chase_points, t.exit_chase_points, t.status, t.note, t.instrument, t.review_key, CASE WHEN LENGTH(TRIM(COALESCE(r.review_note, ''))) > 0 THEN 1 ELSE 0 END AS has_review_note, EXISTS (SELECT 1 FROM trade_review_attachments a WHERE a.journal_id = t.journal_id AND a.review_key = t.review_key AND a.removed_utc IS NULL) AS has_review_image, t.source_timeframe, t.strategy, t.entry_name, t.exit_name";
    private const string TradeReviewColumns = "id, journal_id, review_key, revision, review_note, setup, tags_json, planned_entry_price, planned_stop_price, planned_target_price, planned_risk_points, planned_risk_currency, exchange_fees, nfa_fees, clearing_fees, all_in_commission, plan_adherence, process_rating, mistakes, lessons, updated_utc, emotional_state, entry_grade, management_grade, exit_grade";
    private const string FillColumns = "id, journal_id, import_batch_id, source_type, source_key, activity_type, order_action_source, event_utc, transaction_utc, source_time_text, symbol, account, side, quantity, price, price2, filled_quantity, open_close, order_type, order_status, parent_order_id, high, low, note, position_quantity, order_id, service_order_id, exchange_order_id, fill_execution_id, client_order_id, time_in_force, username, is_automated, account_balance, fees, exchange_fee_per_contract, nfa_fee_per_contract, clearing_fee_per_contract, row_number, instrument, point_value, tick_size, source_timeframe";
    private const string OrderEventColumns = "id, journal_id, import_batch_id, source_type, source_key, order_action_source, event_utc, transaction_utc, source_time_text, symbol, account, internal_order_id, service_order_id, parent_order_id, exchange_order_id, fill_execution_id, order_type, order_status, side, open_close, price, price2, quantity, filled_quantity, fill_price, position_quantity, note, client_order_id, time_in_force, username, is_automated, fees, row_number, instrument";
    private const string AccountBalanceColumns = "id, journal_id, import_batch_id, source_type, source_key, event_utc, transaction_utc, source_time_text, account, balance, note, row_number";
    private const string AccountTransactionColumns = "id, journal_id, transaction_type, effective_utc, amount, note, revision, created_utc, updated_utc, deleted_utc";
    private const string AccountTransactionHistoryColumns = "id, journal_id, transaction_id, revision, action, before_json, after_json, created_utc";
    private const string BrokerFeeProfileColumns = "id, journal_id, name, instrument, notes, commission_per_contract_side, exchange_per_contract_side, nfa_fee_per_contract_side, clearing_per_contract_side, platform_monthly, data_monthly, other_monthly, revision, created_utc, updated_utc";
    private const string MarketFeatureColumns = "feature_version, source_interval, symbol, trade_date, open, high, low, close, rth_range_points, atr20, normalized_range, open_to_close_points, directional_efficiency, path_efficiency, close_location, vwap_crossings, percent_session_above_vwap, percent_session_below_vwap, percent_higher_highs, percent_higher_lows, percent_lower_highs, percent_lower_lows, maximum_favorable_directional_excursion, maximum_countertrend_excursion, overnight_high, overnight_low, overnight_range, overnight_direction, gap_from_prior_rth_close, gap_direction, volatility_measure_points, direction, rth_bar_count, overnight_bar_count, updated_utc";
    private readonly string _connectionString;
    private readonly string _databasePath;
    private long _orderEventsVersion;

    public string DatabasePath => _databasePath;
    public long DatabaseSizeBytes => File.Exists(_databasePath) ? new FileInfo(_databasePath).Length : 0L;

    public TradeFoundryDb(IOptions<StorageOptions> options)
    {
        var storage = options.Value;
        var directory = ResolveDataDirectory(storage);
        Directory.CreateDirectory(directory);
        var fileName = ResolveDatabaseFileName(storage);
        _databasePath = Path.Combine(directory, fileName);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        Initialize();
    }

    public static string ResolveDataDirectory(StorageOptions storage) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(storage.DataDirectory) ? "data" : storage.DataDirectory);

    public static string ResolveDatabaseFileName(StorageOptions storage) =>
        string.IsNullOrWhiteSpace(storage.DatabaseFileName) ? "journal.db" : storage.DatabaseFileName;

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using (var foreignKeys = connection.CreateCommand())
        {
            foreignKeys.CommandText = "PRAGMA foreign_keys = ON";
            foreignKeys.ExecuteNonQuery();
        }
        using (var busyTimeout = connection.CreateCommand())
        {
            busyTimeout.CommandText = "PRAGMA busy_timeout = 5000";
            busyTimeout.ExecuteNonQuery();
        }
        using (var journalMode = connection.CreateCommand())
        {
            journalMode.CommandText = "PRAGMA journal_mode = WAL";
            journalMode.ExecuteScalar();
        }
        return connection;
    }

    private void Initialize()
    {
        using (var connection = OpenConnection())
        {
        EnsureSchemaNotNewer(connection);
        var statements = new[]
        {
            "CREATE TABLE IF NOT EXISTS app_users (id TEXT PRIMARY KEY, display_name TEXT NOT NULL, password_hash TEXT NOT NULL, created_utc TEXT NOT NULL)",
            "CREATE TABLE IF NOT EXISTS journals (id TEXT PRIMARY KEY, owner_user_id TEXT NOT NULL REFERENCES app_users(id), name TEXT NOT NULL, execution_context TEXT NOT NULL, labels TEXT NOT NULL DEFAULT '', description_lexical_state_json TEXT NOT NULL DEFAULT '', timezone TEXT NOT NULL DEFAULT 'UTC', currency TEXT NOT NULL DEFAULT 'USD', grouping_policy TEXT NOT NULL DEFAULT 'flat_to_flat', starting_equity TEXT NULL, created_utc TEXT NOT NULL, archived INTEGER NOT NULL DEFAULT 0)",
            "CREATE TABLE IF NOT EXISTS journal_mae_targets (journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, instrument_code TEXT NOT NULL DEFAULT '', target_per_contract TEXT NOT NULL CHECK(CAST(target_per_contract AS REAL) > 0), updated_utc TEXT NOT NULL, PRIMARY KEY(journal_id, instrument_code))",
            "CREATE TABLE IF NOT EXISTS journal_daily_limits (journal_id TEXT PRIMARY KEY REFERENCES journals(id) ON DELETE CASCADE, max_daily_loss TEXT NULL, daily_profit_goal TEXT NULL, revenge_window_minutes INTEGER NOT NULL DEFAULT 5, updated_utc TEXT NOT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_journals_owner ON journals(owner_user_id, archived, created_utc)",
            "CREATE TABLE IF NOT EXISTS instruments (id TEXT PRIMARY KEY, code TEXT NOT NULL UNIQUE, default_commission TEXT NULL, exchange_fee_per_contract TEXT NULL, nfa_fee_per_contract TEXT NULL, clearing_fee_per_contract TEXT NULL, point_value TEXT NOT NULL, tick_size TEXT NOT NULL DEFAULT '0', created_utc TEXT NOT NULL)",
            "CREATE TABLE IF NOT EXISTS source_instrument_mappings (id TEXT PRIMARY KEY, application_key TEXT NOT NULL, match_regex TEXT NOT NULL, instrument_code TEXT NOT NULL REFERENCES instruments(code), commission_override TEXT NULL, position INTEGER NOT NULL DEFAULT 0, created_utc TEXT NOT NULL, UNIQUE(application_key, match_regex))",
            "CREATE INDEX IF NOT EXISTS ix_source_instrument_mappings_application ON source_instrument_mappings(application_key, position, id)",
            "CREATE TABLE IF NOT EXISTS app_settings (settings_key TEXT PRIMARY KEY, settings_value TEXT NOT NULL)",
            "CREATE TABLE IF NOT EXISTS import_batches (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id), file_name TEXT NOT NULL, source_application TEXT NOT NULL DEFAULT '', source_type TEXT NOT NULL, imported_utc TEXT NOT NULL, total_rows INTEGER NOT NULL, new_rows INTEGER NOT NULL, duplicate_rows INTEGER NOT NULL, status TEXT NOT NULL, message TEXT NOT NULL DEFAULT '')",
            "CREATE TABLE IF NOT EXISTS watched_import_files (journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, file_path TEXT NOT NULL, content_hash TEXT NOT NULL, status TEXT NOT NULL, message TEXT NOT NULL DEFAULT '', updated_utc TEXT NOT NULL, import_batch_id TEXT NULL REFERENCES import_batches(id) ON DELETE SET NULL, PRIMARY KEY(journal_id, file_path))",
            "CREATE INDEX IF NOT EXISTS ix_import_batches_journal ON import_batches(journal_id, imported_utc DESC)",
            "CREATE TABLE IF NOT EXISTS raw_records (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id), import_batch_id TEXT NOT NULL REFERENCES import_batches(id), source_type TEXT NOT NULL, source_key TEXT NOT NULL, row_number INTEGER NOT NULL, payload_json TEXT NOT NULL, status TEXT NOT NULL, error TEXT NOT NULL DEFAULT '', UNIQUE(journal_id, source_type, source_key))",
            "CREATE TABLE IF NOT EXISTS fills (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id), import_batch_id TEXT NOT NULL REFERENCES import_batches(id), source_type TEXT NOT NULL, source_key TEXT NOT NULL, activity_type TEXT NOT NULL DEFAULT 'Fills', order_action_source TEXT NOT NULL DEFAULT '', event_utc TEXT NOT NULL, transaction_utc TEXT NULL, source_time_text TEXT NOT NULL DEFAULT '', symbol TEXT NOT NULL, account TEXT NOT NULL DEFAULT '', side TEXT NOT NULL, quantity INTEGER NOT NULL, price TEXT NOT NULL, price2 TEXT NULL, filled_quantity INTEGER NULL, open_close TEXT NOT NULL DEFAULT '', order_type TEXT NOT NULL DEFAULT '', order_status TEXT NOT NULL DEFAULT '', parent_order_id TEXT NOT NULL DEFAULT '', high TEXT NULL, low TEXT NULL, note TEXT NOT NULL DEFAULT '', position_quantity INTEGER NULL, order_id TEXT NOT NULL DEFAULT '', service_order_id TEXT NOT NULL DEFAULT '', exchange_order_id TEXT NOT NULL DEFAULT '', fill_execution_id TEXT NOT NULL DEFAULT '', client_order_id TEXT NOT NULL DEFAULT '', time_in_force TEXT NOT NULL DEFAULT '', username TEXT NOT NULL DEFAULT '', is_automated INTEGER NULL, account_balance TEXT NULL, fees TEXT NOT NULL DEFAULT '0', exchange_fee_per_contract TEXT NULL, nfa_fee_per_contract TEXT NULL, clearing_fee_per_contract TEXT NULL, row_number INTEGER NOT NULL, instrument TEXT NOT NULL DEFAULT '', point_value TEXT NOT NULL DEFAULT '0', tick_size TEXT NOT NULL DEFAULT '0', source_timeframe TEXT NOT NULL DEFAULT '', UNIQUE(journal_id, source_type, source_key))",
            "CREATE INDEX IF NOT EXISTS ix_fills_journal_time ON fills(journal_id, symbol, account, event_utc, row_number)",
            "CREATE TABLE IF NOT EXISTS trades (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id), import_batch_id TEXT NULL REFERENCES import_batches(id), source_type TEXT NOT NULL, source_key TEXT NOT NULL, grouping_policy TEXT NOT NULL, sequence INTEGER NOT NULL, symbol TEXT NOT NULL, account TEXT NOT NULL DEFAULT '', direction TEXT NOT NULL, entry_utc TEXT NOT NULL, exit_utc TEXT NULL, entry_price TEXT NOT NULL, exit_price TEXT NULL, quantity INTEGER NOT NULL, closed_quantity INTEGER NOT NULL, gross_points TEXT NOT NULL DEFAULT '0', average_points TEXT NOT NULL DEFAULT '0', gross_pnl TEXT NOT NULL DEFAULT '0', exchange_fees TEXT NOT NULL DEFAULT '0', nfa_fees TEXT NOT NULL DEFAULT '0', clearing_fees TEXT NOT NULL DEFAULT '0', fees TEXT NOT NULL DEFAULT '0', net_pnl TEXT NOT NULL DEFAULT '0', mae_points TEXT NULL, mfe_points TEXT NULL, point_value TEXT NOT NULL DEFAULT '1', tick_size TEXT NOT NULL DEFAULT '0', initial_stop_price TEXT NULL, initial_target_price TEXT NULL, initial_risk_points TEXT NULL, initial_risk_currency TEXT NULL, r_multiple TEXT NULL, exit_type TEXT NOT NULL DEFAULT '', entry_order_price TEXT NULL, exit_order_price TEXT NULL, entry_chase_points TEXT NULL, exit_chase_points TEXT NULL, status TEXT NOT NULL, note TEXT NOT NULL DEFAULT '', created_utc TEXT NOT NULL, instrument TEXT NOT NULL DEFAULT '', review_key TEXT NOT NULL DEFAULT '', source_timeframe TEXT NOT NULL DEFAULT '', UNIQUE(journal_id, source_type, source_key))",
            "CREATE INDEX IF NOT EXISTS ix_trades_journal_time ON trades(journal_id, entry_utc)",
            "CREATE INDEX IF NOT EXISTS ix_trades_journal_status_time ON trades(journal_id, status, entry_utc)",
            "CREATE INDEX IF NOT EXISTS ix_trades_journal_symbol_time ON trades(journal_id, symbol, entry_utc)",
            "CREATE TABLE IF NOT EXISTS trade_fill_allocations (trade_id TEXT NOT NULL REFERENCES trades(id) ON DELETE CASCADE, fill_id TEXT NOT NULL REFERENCES fills(id) ON DELETE CASCADE, quantity INTEGER NOT NULL, PRIMARY KEY(trade_id, fill_id))",
            "CREATE TABLE IF NOT EXISTS trading_setups (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, name TEXT NOT NULL, short_description TEXT NOT NULL DEFAULT '', detailed_description TEXT NOT NULL DEFAULT '', category TEXT NOT NULL DEFAULT '', active INTEGER NOT NULL DEFAULT 1, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, UNIQUE(journal_id, name))",
            "CREATE INDEX IF NOT EXISTS ix_trading_setups_journal_active ON trading_setups(journal_id, active, name COLLATE NOCASE)",
            "CREATE TABLE IF NOT EXISTS trading_setup_versions (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, setup_id TEXT NOT NULL REFERENCES trading_setups(id) ON DELETE CASCADE, version INTEGER NOT NULL, notes TEXT NOT NULL DEFAULT '', created_utc TEXT NOT NULL, UNIQUE(setup_id, version))",
            "CREATE INDEX IF NOT EXISTS ix_trading_setup_versions_journal_setup ON trading_setup_versions(journal_id, setup_id, version DESC)",
            "CREATE TABLE IF NOT EXISTS trading_setup_criteria (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, setup_version_id TEXT NOT NULL REFERENCES trading_setup_versions(id) ON DELETE CASCADE, name TEXT NOT NULL, description TEXT NOT NULL DEFAULT '', criterion_type TEXT NOT NULL CHECK(criterion_type IN ('required', 'supporting', 'disqualifier', 'context')), display_order INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 1, evaluation_mode TEXT NOT NULL CHECK(evaluation_mode IN ('manual', 'automatic', 'suggested')), rule_metadata_json TEXT NOT NULL DEFAULT '', stage TEXT NOT NULL CHECK(stage IN ('context', 'setup', 'trigger', 'management', 'exit')), created_utc TEXT NOT NULL, UNIQUE(setup_version_id, name))",
            "CREATE INDEX IF NOT EXISTS ix_trading_setup_criteria_version_type_order ON trading_setup_criteria(setup_version_id, criterion_type, active, display_order)",
            "CREATE TABLE IF NOT EXISTS trade_setups (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, trade_id TEXT NOT NULL REFERENCES trades(id) ON DELETE CASCADE, setup_version_id TEXT NOT NULL REFERENCES trading_setup_versions(id) ON DELETE RESTRICT, role TEXT NOT NULL CHECK(role IN ('primary', 'secondary')), note TEXT NOT NULL DEFAULT '', created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, UNIQUE(trade_id, setup_version_id))",
            "CREATE UNIQUE INDEX IF NOT EXISTS ix_trade_setups_primary ON trade_setups(journal_id, trade_id) WHERE role = 'primary'",
            "CREATE INDEX IF NOT EXISTS ix_trade_setups_journal_trade ON trade_setups(journal_id, trade_id, role)",
            "CREATE INDEX IF NOT EXISTS ix_trade_setups_journal_version ON trade_setups(journal_id, setup_version_id, trade_id)",
            "CREATE TABLE IF NOT EXISTS trade_setup_criterion_evaluations (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, trade_id TEXT NOT NULL REFERENCES trades(id) ON DELETE CASCADE, trade_setup_id TEXT NOT NULL REFERENCES trade_setups(id) ON DELETE CASCADE, setup_version_id TEXT NOT NULL REFERENCES trading_setup_versions(id) ON DELETE RESTRICT, criterion_id TEXT NOT NULL REFERENCES trading_setup_criteria(id) ON DELETE RESTRICT, evaluation_state TEXT NOT NULL CHECK(evaluation_state IN ('met', 'not_met', 'unknown', 'not_applicable')), note TEXT NOT NULL DEFAULT '', evaluation_source TEXT NOT NULL CHECK(evaluation_source IN ('manual', 'automatic', 'suggested', 'override')), evaluated_utc TEXT NOT NULL, UNIQUE(trade_setup_id, criterion_id))",
            "CREATE INDEX IF NOT EXISTS ix_trade_setup_evaluations_trade ON trade_setup_criterion_evaluations(journal_id, trade_id, trade_setup_id)",
            "CREATE INDEX IF NOT EXISTS ix_trade_setup_evaluations_version_criterion ON trade_setup_criterion_evaluations(journal_id, setup_version_id, criterion_id, evaluation_state)",
            "CREATE TABLE IF NOT EXISTS trade_review_annotations (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, review_key TEXT NOT NULL, revision INTEGER NOT NULL, review_note TEXT NOT NULL DEFAULT '', setup TEXT NOT NULL DEFAULT '', tags_json TEXT NOT NULL DEFAULT '[]', planned_entry_price TEXT NULL, planned_stop_price TEXT NULL, planned_target_price TEXT NULL, planned_risk_points TEXT NULL, planned_risk_currency TEXT NULL, exchange_fees TEXT NULL, nfa_fees TEXT NULL, clearing_fees TEXT NULL, all_in_commission TEXT NULL, plan_adherence TEXT NOT NULL DEFAULT '', process_rating INTEGER NULL, mistakes TEXT NOT NULL DEFAULT '', lessons TEXT NOT NULL DEFAULT '', updated_utc TEXT NOT NULL, emotional_state TEXT NOT NULL DEFAULT '', entry_grade TEXT NOT NULL DEFAULT '', management_grade TEXT NOT NULL DEFAULT '', exit_grade TEXT NOT NULL DEFAULT '', UNIQUE(journal_id, review_key))",
            "CREATE INDEX IF NOT EXISTS ix_trade_review_annotations_journal ON trade_review_annotations(journal_id, updated_utc DESC)",
            "CREATE TABLE IF NOT EXISTS trade_review_history (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, review_key TEXT NOT NULL, revision INTEGER NOT NULL, action TEXT NOT NULL, before_json TEXT NOT NULL DEFAULT '{}', after_json TEXT NOT NULL DEFAULT '{}', reason TEXT NOT NULL DEFAULT '', created_utc TEXT NOT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_trade_review_history_trade ON trade_review_history(journal_id, review_key, revision DESC)",
            "CREATE TABLE IF NOT EXISTS trade_review_attachments (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, review_key TEXT NOT NULL, storage_key TEXT NOT NULL, original_file_name TEXT NOT NULL, caption TEXT NOT NULL DEFAULT '', content_type TEXT NOT NULL, length INTEGER NOT NULL, created_utc TEXT NOT NULL, removed_utc TEXT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_trade_review_attachments_trade ON trade_review_attachments(journal_id, review_key, created_utc DESC)",
            "CREATE TABLE IF NOT EXISTS daily_review_journals (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, review_date TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 0, editor_state_json TEXT NOT NULL DEFAULT '', search_text TEXT NULL, updated_utc TEXT NULL, UNIQUE(journal_id, review_date))",
            "CREATE INDEX IF NOT EXISTS ix_daily_review_journals_journal_date ON daily_review_journals(journal_id, review_date)",
            "CREATE TABLE IF NOT EXISTS daily_journal_images (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, review_date TEXT NOT NULL, storage_key TEXT NOT NULL, original_file_name TEXT NOT NULL, content_type TEXT NOT NULL, length INTEGER NOT NULL, created_utc TEXT NOT NULL, UNIQUE(journal_id, review_date, storage_key))",
            "CREATE INDEX IF NOT EXISTS ix_daily_journal_images_date ON daily_journal_images(journal_id, review_date, created_utc)",
            "CREATE TABLE IF NOT EXISTS daily_review_journal_history (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, review_date TEXT NOT NULL, revision INTEGER NOT NULL, action TEXT NOT NULL, before_json TEXT NOT NULL DEFAULT '{}', after_json TEXT NOT NULL DEFAULT '{}', reason TEXT NOT NULL DEFAULT '', created_utc TEXT NOT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_daily_review_journal_history_date ON daily_review_journal_history(journal_id, review_date, revision DESC)",
            "CREATE TABLE IF NOT EXISTS order_events (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id), import_batch_id TEXT NOT NULL REFERENCES import_batches(id), source_type TEXT NOT NULL, source_key TEXT NOT NULL, order_action_source TEXT NOT NULL DEFAULT '', event_utc TEXT NOT NULL, transaction_utc TEXT NULL, source_time_text TEXT NOT NULL DEFAULT '', symbol TEXT NOT NULL DEFAULT '', account TEXT NOT NULL DEFAULT '', internal_order_id TEXT NOT NULL DEFAULT '', service_order_id TEXT NOT NULL DEFAULT '', parent_order_id TEXT NOT NULL DEFAULT '', exchange_order_id TEXT NOT NULL DEFAULT '', fill_execution_id TEXT NOT NULL DEFAULT '', order_type TEXT NOT NULL DEFAULT '', order_status TEXT NOT NULL DEFAULT '', side TEXT NOT NULL DEFAULT '', open_close TEXT NOT NULL DEFAULT '', price TEXT NULL, price2 TEXT NULL, quantity INTEGER NULL, filled_quantity INTEGER NULL, fill_price TEXT NULL, position_quantity INTEGER NULL, note TEXT NOT NULL DEFAULT '', client_order_id TEXT NOT NULL DEFAULT '', time_in_force TEXT NOT NULL DEFAULT '', username TEXT NOT NULL DEFAULT '', is_automated INTEGER NULL, fees TEXT NOT NULL DEFAULT '0', row_number INTEGER NOT NULL, instrument TEXT NOT NULL DEFAULT '', UNIQUE(journal_id, source_type, source_key))",
            "CREATE INDEX IF NOT EXISTS ix_order_events_journal_order_time ON order_events(journal_id, account, symbol, internal_order_id, event_utc, row_number)",
            "CREATE INDEX IF NOT EXISTS ix_order_events_journal_parent ON order_events(journal_id, parent_order_id, event_utc)",
            "CREATE INDEX IF NOT EXISTS ix_order_events_journal_lifecycle ON order_events(journal_id, account, symbol, internal_order_id, event_utc, row_number, source_key, order_status, order_action_source)",
            "CREATE TABLE IF NOT EXISTS account_balance_events (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id), import_batch_id TEXT NOT NULL REFERENCES import_batches(id), source_type TEXT NOT NULL, source_key TEXT NOT NULL, event_utc TEXT NOT NULL, transaction_utc TEXT NULL, source_time_text TEXT NOT NULL DEFAULT '', account TEXT NOT NULL DEFAULT '', balance TEXT NULL, note TEXT NOT NULL DEFAULT '', row_number INTEGER NOT NULL, UNIQUE(journal_id, source_type, source_key))",
            "CREATE INDEX IF NOT EXISTS ix_account_balance_events_journal_time ON account_balance_events(journal_id, account, event_utc, row_number)",
            "CREATE TABLE IF NOT EXISTS account_transactions (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, transaction_type TEXT NOT NULL CHECK(transaction_type IN ('deposit', 'withdrawal', 'correction')), effective_utc TEXT NOT NULL, amount TEXT NOT NULL, note TEXT NOT NULL DEFAULT '', revision INTEGER NOT NULL DEFAULT 1, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, deleted_utc TEXT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_account_transactions_journal_time ON account_transactions(journal_id, effective_utc, created_utc, id)",
            "CREATE TABLE IF NOT EXISTS account_transaction_history (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, transaction_id TEXT NOT NULL REFERENCES account_transactions(id) ON DELETE CASCADE, revision INTEGER NOT NULL, action TEXT NOT NULL, before_json TEXT NOT NULL DEFAULT '{}', after_json TEXT NOT NULL DEFAULT '{}', created_utc TEXT NOT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_account_transaction_history_transaction ON account_transaction_history(journal_id, transaction_id, revision DESC)",
            "CREATE TABLE IF NOT EXISTS broker_fee_profiles (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, name TEXT NOT NULL, instrument TEXT NOT NULL DEFAULT '*', notes TEXT NOT NULL DEFAULT '', commission_per_contract_side TEXT NULL, exchange_per_contract_side TEXT NULL, nfa_fee_per_contract_side TEXT NULL, clearing_per_contract_side TEXT NULL, platform_monthly TEXT NULL, data_monthly TEXT NULL, other_monthly TEXT NULL, revision INTEGER NOT NULL DEFAULT 1, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, UNIQUE(journal_id, name, instrument))",
            "CREATE INDEX IF NOT EXISTS ix_broker_fee_profiles_journal_instrument ON broker_fee_profiles(journal_id, instrument, name)",
            "CREATE TABLE IF NOT EXISTS broker_fee_profile_history (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, profile_id TEXT NOT NULL REFERENCES broker_fee_profiles(id) ON DELETE CASCADE, revision INTEGER NOT NULL, action TEXT NOT NULL, before_json TEXT NOT NULL DEFAULT '{}', after_json TEXT NOT NULL DEFAULT '{}', created_utc TEXT NOT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_broker_fee_profile_history_profile ON broker_fee_profile_history(journal_id, profile_id, revision DESC)",
            "CREATE TABLE IF NOT EXISTS benchmark_series (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, symbol TEXT NOT NULL, interval TEXT NOT NULL DEFAULT '1d', series_key TEXT NOT NULL UNIQUE, created_utc TEXT NOT NULL, provider TEXT NOT NULL DEFAULT 'Imported CSV', source_url TEXT NOT NULL DEFAULT '', last_fetched_utc TEXT NULL, last_attempted_utc TEXT NULL, requested_start TEXT NULL, requested_end TEXT NULL, last_error TEXT NOT NULL DEFAULT '')",
            "CREATE TABLE IF NOT EXISTS benchmark_points (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, series_id TEXT NOT NULL REFERENCES benchmark_series(id) ON DELETE CASCADE, import_batch_id TEXT NULL REFERENCES import_batches(id) ON DELETE SET NULL, source_type TEXT NOT NULL, source_key TEXT NOT NULL, event_utc TEXT NOT NULL, value TEXT NOT NULL, source_time_text TEXT NOT NULL DEFAULT '', row_number INTEGER NOT NULL, UNIQUE(journal_id, source_type, source_key), UNIQUE(series_id, event_utc))",
            "CREATE INDEX IF NOT EXISTS ix_benchmark_points_series_time ON benchmark_points(series_id, event_utc)",
            "CREATE TABLE IF NOT EXISTS bar_series (id TEXT PRIMARY KEY, symbol TEXT NOT NULL, interval TEXT NOT NULL, series_key TEXT NOT NULL UNIQUE, created_utc TEXT NOT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_bar_series_symbol_interval ON bar_series(symbol, interval)",
            "CREATE TABLE IF NOT EXISTS journal_bar_series (journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, series_id TEXT NOT NULL REFERENCES bar_series(id) ON DELETE CASCADE, PRIMARY KEY(journal_id, series_id))",
            "CREATE INDEX IF NOT EXISTS ix_journal_bar_series_series ON journal_bar_series(series_id, journal_id)",
            "CREATE TABLE IF NOT EXISTS bars (id TEXT PRIMARY KEY, series_id TEXT NOT NULL REFERENCES bar_series(id) ON DELETE CASCADE, import_batch_id TEXT NULL REFERENCES import_batches(id) ON DELETE SET NULL, event_utc TEXT NOT NULL, open TEXT NOT NULL, high TEXT NOT NULL, low TEXT NOT NULL, close TEXT NOT NULL, volume INTEGER NULL, number_of_trades INTEGER NULL, bid_volume INTEGER NULL, ask_volume INTEGER NULL, UNIQUE(series_id, event_utc))",
            "CREATE INDEX IF NOT EXISTS ix_bars_series_time ON bars(series_id, event_utc)",
            "CREATE TABLE IF NOT EXISTS bar_imports (import_batch_id TEXT NOT NULL REFERENCES import_batches(id) ON DELETE CASCADE, bar_id TEXT NOT NULL REFERENCES bars(id) ON DELETE CASCADE, PRIMARY KEY(import_batch_id, bar_id))",
            "CREATE INDEX IF NOT EXISTS ix_bar_imports_bar ON bar_imports(bar_id)",
            "CREATE TABLE IF NOT EXISTS market_day_features (feature_version TEXT NOT NULL, source_interval TEXT NOT NULL, symbol TEXT NOT NULL, trade_date TEXT NOT NULL, open TEXT NOT NULL, high TEXT NOT NULL, low TEXT NOT NULL, close TEXT NOT NULL, rth_range_points TEXT NOT NULL, atr20 TEXT NULL, normalized_range TEXT NULL, open_to_close_points TEXT NOT NULL, directional_efficiency TEXT NOT NULL, path_efficiency TEXT NOT NULL, close_location TEXT NULL, vwap_crossings INTEGER NOT NULL, percent_session_above_vwap TEXT NULL, percent_session_below_vwap TEXT NULL, percent_higher_highs TEXT NULL, percent_higher_lows TEXT NULL, percent_lower_highs TEXT NULL, percent_lower_lows TEXT NULL, maximum_favorable_directional_excursion TEXT NULL, maximum_countertrend_excursion TEXT NULL, overnight_high TEXT NULL, overnight_low TEXT NULL, overnight_range TEXT NULL, overnight_direction TEXT NOT NULL, gap_from_prior_rth_close TEXT NULL, gap_direction TEXT NOT NULL, volatility_measure_points TEXT NULL, direction TEXT NOT NULL, rth_bar_count INTEGER NOT NULL, overnight_bar_count INTEGER NOT NULL, updated_utc TEXT NOT NULL, PRIMARY KEY(feature_version, source_interval, symbol, trade_date))",
            "CREATE INDEX IF NOT EXISTS ix_market_day_features_symbol_date ON market_day_features(symbol, feature_version, source_interval, trade_date)",
            "CREATE TABLE IF NOT EXISTS market_feature_dirty_ranges (id TEXT PRIMARY KEY, symbol TEXT NOT NULL, start_date TEXT NOT NULL, end_date TEXT NOT NULL, created_utc TEXT NOT NULL, UNIQUE(symbol, start_date, end_date))",
            "CREATE INDEX IF NOT EXISTS ix_market_feature_dirty_ranges_symbol_date ON market_feature_dirty_ranges(symbol, start_date, end_date)",
            "CREATE TABLE IF NOT EXISTS mcp_access_tokens (id TEXT PRIMARY KEY, owner_user_id TEXT NOT NULL REFERENCES app_users(id), name TEXT NOT NULL, token_prefix TEXT NOT NULL, token_hash TEXT NOT NULL UNIQUE, scopes TEXT NOT NULL DEFAULT 'read', created_utc TEXT NOT NULL, last_used_utc TEXT NULL, revoked_utc TEXT NULL)",
            "CREATE INDEX IF NOT EXISTS ix_mcp_access_tokens_owner ON mcp_access_tokens(owner_user_id, revoked_utc, created_utc)",
            "CREATE TABLE IF NOT EXISTS mcp_token_journals (token_id TEXT NOT NULL REFERENCES mcp_access_tokens(id) ON DELETE CASCADE, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, PRIMARY KEY(token_id, journal_id))",
            "CREATE INDEX IF NOT EXISTS ix_mcp_token_journals_journal ON mcp_token_journals(journal_id, token_id)"
        };
        foreach (var statement in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }

        InitializeExpenses(connection);
        InitializePublishing(connection);
        InitializeSavedFilters(connection);
        InitializeCustomPages(connection);
        InitializeDailyRatings(connection);
        InitializeAi(connection);
        InitializeAiReviews(connection);
        InitializeAiPrompts(connection);
        InitializeSessionPlans(connection);
        InitializeAiBriefFeedback(connection);
        InitializeSocial(connection);
        InitializeBackup(connection);
        InitializeBrokerStatements(connection);
        InitializePatternDiscovery(connection);

        // The application started without migrations, so keep schema upgrades
        // additive and idempotent for existing local SQLite files.
        EnsureColumn(connection, "journals", "starting_equity", "TEXT NULL");
        EnsureColumn(connection, "journals", "description_lexical_state_json", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "journals", "import_watch_directory", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "journals", "import_watch_file", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "journals", "import_watch_file_enabled", "INTEGER NOT NULL DEFAULT 0");
        using (var watchDirectoryIndex = connection.CreateCommand())
        {
            watchDirectoryIndex.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS ix_journals_import_watch_directory ON journals(import_watch_directory COLLATE NOCASE) WHERE archived = 0 AND import_watch_directory <> ''";
            watchDirectoryIndex.ExecuteNonQuery();
        }
        EnsureColumn(connection, "daily_review_journals", "editor_state_json", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "import_batches", "source_application", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "benchmark_series", "provider", "TEXT NOT NULL DEFAULT 'Imported CSV'");
        EnsureColumn(connection, "benchmark_series", "source_url", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "benchmark_series", "last_fetched_utc", "TEXT NULL");
        EnsureColumn(connection, "benchmark_series", "last_attempted_utc", "TEXT NULL");
        EnsureColumn(connection, "benchmark_series", "requested_start", "TEXT NULL");
        EnsureColumn(connection, "benchmark_series", "requested_end", "TEXT NULL");
        EnsureColumn(connection, "benchmark_series", "last_error", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "activity_type", "TEXT NOT NULL DEFAULT 'Fills'");
        EnsureColumn(connection, "fills", "order_action_source", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "transaction_utc", "TEXT NULL");
        EnsureColumn(connection, "fills", "price2", "TEXT NULL");
        EnsureColumn(connection, "fills", "filled_quantity", "INTEGER NULL");
        EnsureColumn(connection, "fills", "order_type", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "order_status", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "parent_order_id", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "exchange_order_id", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "fill_execution_id", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "client_order_id", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "time_in_force", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "username", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "is_automated", "INTEGER NULL");
        EnsureColumn(connection, "fills", "account_balance", "TEXT NULL");
        EnsureColumn(connection, "fills", "instrument", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "point_value", "TEXT NOT NULL DEFAULT '0'");
        EnsureColumn(connection, "fills", "tick_size", "TEXT NOT NULL DEFAULT '0'");
        EnsureColumn(connection, "fills", "source_timeframe", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "order_events", "order_action_source", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "order_events", "service_order_id", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "order_events", "instrument", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trades", "point_value", "TEXT NOT NULL DEFAULT '1'");
        EnsureColumn(connection, "trades", "tick_size", "TEXT NOT NULL DEFAULT '0'");
        EnsureColumn(connection, "trades", "initial_stop_price", "TEXT NULL");
        EnsureColumn(connection, "trades", "initial_target_price", "TEXT NULL");
        EnsureColumn(connection, "trades", "initial_risk_points", "TEXT NULL");
        EnsureColumn(connection, "trades", "initial_risk_currency", "TEXT NULL");
        EnsureColumn(connection, "trades", "r_multiple", "TEXT NULL");
        EnsureColumn(connection, "trades", "exit_type", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trades", "entry_order_price", "TEXT NULL");
        EnsureColumn(connection, "trades", "exit_order_price", "TEXT NULL");
        EnsureColumn(connection, "trades", "entry_chase_points", "TEXT NULL");
        EnsureColumn(connection, "trades", "exit_chase_points", "TEXT NULL");
        EnsureColumn(connection, "trades", "instrument", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trades", "review_key", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trades", "source_timeframe", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trades", "exchange_fees", "TEXT NOT NULL DEFAULT '0'");
        EnsureColumn(connection, "trades", "nfa_fees", "TEXT NOT NULL DEFAULT '0'");
        EnsureColumn(connection, "trades", "clearing_fees", "TEXT NOT NULL DEFAULT '0'");
        EnsureColumn(connection, "trades", "strategy", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trades", "entry_name", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trades", "exit_name", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "fills", "exchange_fee_per_contract", "TEXT NULL");
        EnsureColumn(connection, "fills", "nfa_fee_per_contract", "TEXT NULL");
        EnsureColumn(connection, "fills", "clearing_fee_per_contract", "TEXT NULL");
        EnsureColumn(connection, "instruments", "exchange_fee_per_contract", "TEXT NULL");
        EnsureColumn(connection, "instruments", "nfa_fee_per_contract", "TEXT NULL");
        EnsureColumn(connection, "instruments", "clearing_fee_per_contract", "TEXT NULL");
        EnsureColumn(connection, "trade_review_annotations", "all_in_commission", "TEXT NULL");
        EnsureColumn(connection, "trade_review_annotations", "exchange_fees", "TEXT NULL");
        EnsureColumn(connection, "trade_review_annotations", "nfa_fees", "TEXT NULL");
        EnsureColumn(connection, "trade_review_annotations", "clearing_fees", "TEXT NULL");
        EnsureColumn(connection, "trade_review_annotations", "emotional_state", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trade_review_annotations", "entry_grade", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trade_review_annotations", "management_grade", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trade_review_annotations", "exit_grade", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "trade_review_attachments", "caption", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(connection, "daily_review_journals", "search_text", "TEXT NULL");
        EnsureColumn(connection, "bars", "number_of_trades", "INTEGER NULL");
        EnsureColumn(connection, "bars", "bid_volume", "INTEGER NULL");
        EnsureColumn(connection, "bars", "ask_volume", "INTEGER NULL");

        AllowAccountCorrectionType(connection);
        BackfillTradeReviewKeys(connection);
        BackfillDailyJournalSearchText(connection);
        InitializeTags(connection);
        using (var reviewKeyIndex = connection.CreateCommand())
        {
            reviewKeyIndex.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS ix_trades_journal_review_key ON trades(journal_id, review_key) WHERE review_key <> ''";
            reviewKeyIndex.ExecuteNonQuery();
        }

        SeedInstrumentConfiguration(connection);
        }

        RemoveBarRawRecords();
        CompressRawPayloads();

        // Older Sierra imports may have persisted fixed-point prices before
        // the importer could identify the display price in OrderActionSource.
        // Repair normalized values from immutable raw_records once, then
        // rebuild the derived trades that depend on them.
        RepairSierraPriceScales();

        // Stamp only after every upgrade above has finished, so an interrupted start retries them.
        using (var connection = OpenConnection())
        {
            StampSchemaVersion(connection);
        }
    }

    private static void SeedInstrumentConfiguration(SqliteConnection connection)
    {
        using (var marker = connection.CreateCommand())
        {
            marker.CommandText = "SELECT settings_value FROM app_settings WHERE settings_key = 'instrument_configuration_seeded'";
            if (marker.ExecuteScalar() is not null) return;
        }

        using var transaction = connection.BeginTransaction();
        foreach (var spec in InstrumentCatalog.Defaults)
        {
            using var instrument = connection.CreateCommand();
            instrument.Transaction = transaction;
            instrument.CommandText = "INSERT OR IGNORE INTO instruments (id, code, default_commission, exchange_fee_per_contract, nfa_fee_per_contract, clearing_fee_per_contract, point_value, tick_size, created_utc) VALUES ($id, $code, NULL, NULL, NULL, NULL, $pointValue, $tickSize, $created)";
            instrument.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            instrument.Parameters.AddWithValue("$code", spec.Root);
            instrument.Parameters.AddWithValue("$pointValue", NumberFormat.Decimal(spec.PointValue));
            instrument.Parameters.AddWithValue("$tickSize", NumberFormat.Decimal(spec.TickSize));
            instrument.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            instrument.ExecuteNonQuery();

            var pattern = $"(?<![A-Z0-9]){spec.Root}(?:[FGHJKMNQUVXZ]\\d{{1,4}})?(?![A-Z0-9])";
            using var mapping = connection.CreateCommand();
            mapping.Transaction = transaction;
            mapping.CommandText = "INSERT OR IGNORE INTO source_instrument_mappings (id, application_key, match_regex, instrument_code, commission_override, position, created_utc) VALUES ($id, $application, $regex, $instrument, NULL, $position, $created)";
            mapping.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            mapping.Parameters.AddWithValue("$application", TradeFoundryConstants.SierraChart);
            mapping.Parameters.AddWithValue("$regex", pattern);
            mapping.Parameters.AddWithValue("$instrument", spec.Root);
            mapping.Parameters.AddWithValue("$position", Array.IndexOf(InstrumentCatalog.Defaults.ToArray(), spec));
            mapping.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            mapping.ExecuteNonQuery();
        }

        using (var marker = connection.CreateCommand())
        {
            marker.Transaction = transaction;
            marker.CommandText = "INSERT INTO app_settings (settings_key, settings_value) VALUES ('instrument_configuration_seeded', '1')";
            marker.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static bool HasAppSetting(SqliteConnection connection, SqliteTransaction? transaction, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM app_settings WHERE settings_key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() is not null;
    }

    private static void SetAppSetting(SqliteConnection connection, SqliteTransaction? transaction, string key, string value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO app_settings (settings_key, settings_value) VALUES ($key, $value)";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>Bar payloads duplicated the normalized bars table, so new bar imports keep no raw rows; drop the stored copies once.</summary>
    private void RemoveBarRawRecords()
    {
        using var connection = OpenConnection();
        if (HasAppSetting(connection, null, BarRawPayloadsRemovedMarker)) return;
        using (var transaction = connection.BeginTransaction())
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM raw_records WHERE source_type IN ($sierra, $legacy)";
            delete.Parameters.AddWithValue("$sierra", TradeFoundryConstants.SierraOhlcBars);
            delete.Parameters.AddWithValue("$legacy", TradeFoundryConstants.OhlcvBars);
            delete.ExecuteNonQuery();
            transaction.Commit();
        }
        SetAppSetting(connection, null, BarRawPayloadsRemovedMarker, "1");
    }

    /// <summary>Compresses stored raw payloads once; new payloads are compressed on insert. Plain legacy values still decode as themselves.</summary>
    private void CompressRawPayloads()
    {
        using var connection = OpenConnection();
        if (HasAppSetting(connection, null, RawPayloadsCompressedMarker)) return;
        var pending = new List<(string Id, string Payload)>();
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT id, payload_json FROM raw_records WHERE payload_json <> '' AND payload_json NOT LIKE 'gz1:%'";
            using var reader = query.ExecuteReader();
            while (reader.Read()) pending.Add((reader.GetString(0), EncodeRawPayload(reader.GetString(1))));
        }
        using (var transaction = connection.BeginTransaction())
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE raw_records SET payload_json = $payload WHERE id = $id";
            var payloadParameter = update.Parameters.Add("$payload", SqliteType.Text);
            var idParameter = update.Parameters.Add("$id", SqliteType.Text);
            foreach (var (id, payload) in pending)
            {
                payloadParameter.Value = payload;
                idParameter.Value = id;
                update.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        SetAppSetting(connection, null, RawPayloadsCompressedMarker, "1");
    }

    private static string EncodeRawPayload(string payload)
    {
        if (string.IsNullOrEmpty(payload) || payload.StartsWith(CompressedPayloadPrefix, StringComparison.Ordinal)) return payload;
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(payload));
        return CompressedPayloadPrefix + Convert.ToBase64String(output.ToArray());
    }

    private static string DecodeRawPayload(string stored)
    {
        if (!stored.StartsWith(CompressedPayloadPrefix, StringComparison.Ordinal)) return stored;
        using var input = new MemoryStream(Convert.FromBase64String(stored[CompressedPayloadPrefix.Length..]));
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Runs the startup vacuum in the background so reclaiming pages never delays readiness; busy databases retry briefly.</summary>
    public void QueueVacuumIfNeeded()
    {
        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 12; attempt++)
            {
                try
                {
                    VacuumIfNeeded();
                    return;
                }
                catch (SqliteException) when (attempt < 11)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10));
                }
                catch (SqliteException)
                {
                    return;
                }
            }
        });
    }

    /// <summary>Reclaims freed pages after large deletes; skipped while waste is immaterial so ordinary starts stay fast.</summary>
    private void VacuumIfNeeded()
    {
        using var connection = OpenConnection();
        long pageCount;
        long freelistCount;
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "PRAGMA page_count";
            pageCount = Convert.ToInt64(query.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "PRAGMA freelist_count";
            freelistCount = Convert.ToInt64(query.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        if (pageCount == 0 || freelistCount < 256 || freelistCount * 10 < pageCount) return;
        using var vacuum = connection.CreateCommand();
        vacuum.CommandText = "VACUUM";
        vacuum.ExecuteNonQuery();
    }

    private void RepairSierraPriceScales()
    {
        var repairs = new List<SierraPriceRepair>();
        using (var connection = OpenConnection())
        {
            // The importer has normalized new fills for a long time, so this scan runs only until it has stamped itself done.
            if (HasAppSetting(connection, null, SierraPriceRepairMarker)) return;
            using var query = connection.CreateCommand();
            query.CommandText = "SELECT f.id, f.journal_id, f.price, f.high, f.low, f.symbol, r.payload_json FROM fills f JOIN raw_records r ON r.journal_id = f.journal_id AND r.source_type = f.source_type AND r.source_key = f.source_key WHERE f.source_type = $source";
            query.Parameters.AddWithValue("$source", TradeFoundryConstants.SierraFills);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                if (!TryParseJson(DecodeRawPayload(reader.GetString(6)), out var payload) ||
                    !TryJsonDecimal(payload, out var rawPrice, "fillprice", "price"))
                    continue;

                var symbol = TryJsonString(payload, out var rawSymbol, "symbol", "ticker", "instrument")
                    ? rawSymbol
                    : reader.GetString(5);
                var orderActionSource = TryJsonString(payload, out var sourceText, "orderactionsource") ? sourceText : string.Empty;
                var scale = SierraPriceNormalizer.DetermineScale(rawPrice, symbol, orderActionSource);
                if (scale == 1m) continue;

                var correctedPrice = rawPrice / scale;
                decimal? correctedHigh = TryJsonDecimal(payload, out var rawHigh, "highduringposition", "high") ? rawHigh / scale : null;
                decimal? correctedLow = TryJsonDecimal(payload, out var rawLow, "lowduringposition", "low") ? rawLow / scale : null;
                var currentPrice = ParseDecimal(reader.GetString(2));
                decimal? currentHigh = reader.IsDBNull(3) ? null : ParseDecimal(reader.GetString(3));
                decimal? currentLow = reader.IsDBNull(4) ? null : ParseDecimal(reader.GetString(4));
                if (currentPrice != correctedPrice || currentHigh != correctedHigh || currentLow != correctedLow)
                {
                    repairs.Add(new SierraPriceRepair(
                        Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), correctedPrice, correctedHigh, correctedLow));
                }
            }

            if (repairs.Count > 0)
            {
                using var transaction = connection.BeginTransaction();
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE fills SET price = $price, high = $high, low = $low WHERE id = $id";
                var idParameter = update.Parameters.Add("$id", SqliteType.Text);
                var priceParameter = update.Parameters.Add("$price", SqliteType.Text);
                var highParameter = update.Parameters.Add("$high", SqliteType.Text);
                var lowParameter = update.Parameters.Add("$low", SqliteType.Text);
                foreach (var repair in repairs)
                {
                    idParameter.Value = repair.FillId.ToString("D");
                    priceParameter.Value = NumberFormat.Decimal(repair.Price);
                    highParameter.Value = repair.High.HasValue ? NumberFormat.Decimal(repair.High.Value) : DBNull.Value;
                    lowParameter.Value = repair.Low.HasValue ? NumberFormat.Decimal(repair.Low.Value) : DBNull.Value;
                    update.ExecuteNonQuery();
                }
                transaction.Commit();
            }
        }

        foreach (var journalId in repairs.Select(x => x.JournalId).Distinct())
            RebuildFlatTrades(journalId, GetJournal(journalId)?.GroupingPolicy ?? "flat_to_flat");

        using (var connection = OpenConnection())
            SetAppSetting(connection, null, SierraPriceRepairMarker, "1");
    }

    private static bool TryParseJson(string text, out JsonElement payload)
    {
        payload = default;
        try
        {
            using var document = JsonDocument.Parse(text);
            payload = document.RootElement.Clone();
            return payload.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryJsonDecimal(JsonElement payload, out decimal value, params string[] names)
    {
        value = 0m;
        foreach (var name in names)
        {
            if (!payload.TryGetProperty(name, out var element)) continue;
            if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out value)) return true;
            if (element.ValueKind == JsonValueKind.String && decimal.TryParse(element.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value)) return true;
        }
        return false;
    }

    private static bool TryJsonString(JsonElement payload, out string value, params string[] names)
    {
        value = string.Empty;
        foreach (var name in names)
        {
            if (!payload.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String) continue;
            value = element.GetString() ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }
        return false;
    }

    public bool HasOwner()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM app_users WHERE id = $id)";
        command.Parameters.AddWithValue("$id", TradeFoundryConstants.OwnerUserId);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    public AppUser? GetOwner()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, display_name FROM app_users WHERE id = $id";
        command.Parameters.AddWithValue("$id", TradeFoundryConstants.OwnerUserId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new AppUser { Id = reader.GetString(0), DisplayName = reader.GetString(1) }
            : null;
    }

    public void CreateOwner(string displayName, string passwordHash)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO app_users (id, display_name, password_hash, created_utc) VALUES ($id, $name, $hash, $created)";
        command.Parameters.AddWithValue("$id", TradeFoundryConstants.OwnerUserId);
        command.Parameters.AddWithValue("$name", displayName.Trim());
        command.Parameters.AddWithValue("$hash", passwordHash);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public string? GetOwnerPasswordHash()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT password_hash FROM app_users WHERE id = $id";
        command.Parameters.AddWithValue("$id", TradeFoundryConstants.OwnerUserId);
        return command.ExecuteScalar() as string;
    }

    public bool UpdateOwnerPasswordHash(string passwordHash)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE app_users SET password_hash = $hash WHERE id = $id";
        command.Parameters.AddWithValue("$hash", passwordHash);
        command.Parameters.AddWithValue("$id", TradeFoundryConstants.OwnerUserId);
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<Journal> GetJournals(bool includeArchived = false)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {JournalColumns} FROM journals WHERE owner_user_id = $owner {(includeArchived ? string.Empty : "AND archived = 0")} ORDER BY created_utc";
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        using var reader = command.ExecuteReader();
        var journals = new List<Journal>();
        while (reader.Read()) journals.Add(ReadJournal(reader));
        return journals;
    }

    public MaeTargetSettings GetMaeTargetSettings(Guid journalId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT instrument_code, target_per_contract FROM journal_mae_targets WHERE journal_id = $journal ORDER BY instrument_code";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));

        decimal? defaultTarget = null;
        var instrumentTargets = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var instrument = reader.GetString(0);
            var target = ParseDecimal(reader.GetString(1));
            if (string.IsNullOrEmpty(instrument)) defaultTarget = target;
            else instrumentTargets[instrument] = target;
        }

        return new MaeTargetSettings
        {
            DefaultPerContract = defaultTarget,
            InstrumentTargets = instrumentTargets
        };
    }

    public DailyLimitSettings GetDailyLimitSettings(Guid journalId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT max_daily_loss, daily_profit_goal, revenge_window_minutes FROM journal_daily_limits WHERE journal_id = $journal";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return new DailyLimitSettings();
        return new DailyLimitSettings
        {
            MaxDailyLoss = reader.IsDBNull(0) ? null : ParseDecimal(reader.GetString(0)),
            DailyProfitGoal = reader.IsDBNull(1) ? null : ParseDecimal(reader.GetString(1)),
            RevengeWindowMinutes = reader.GetInt32(2)
        };
    }

    public void SaveDailyLimitSettings(Guid journalId, DailyLimitSettings settings)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        if (settings.MaxDailyLoss is <= 0m)
            throw new ArgumentOutOfRangeException(nameof(settings), "The maximum daily loss must be greater than zero.");
        if (settings.DailyProfitGoal is <= 0m)
            throw new ArgumentOutOfRangeException(nameof(settings), "The daily profit goal must be greater than zero.");
        if (settings.RevengeWindowMinutes is < 1 or > DailyLimitSettings.MaxRevengeWindowMinutes)
            throw new ArgumentOutOfRangeException(nameof(settings), $"The revenge window must be between 1 and {DailyLimitSettings.MaxRevengeWindowMinutes} minutes.");

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO journal_daily_limits (journal_id, max_daily_loss, daily_profit_goal, revenge_window_minutes, updated_utc) VALUES ($journal, $loss, $goal, $window, $updated) "
            + "ON CONFLICT(journal_id) DO UPDATE SET max_daily_loss = excluded.max_daily_loss, daily_profit_goal = excluded.daily_profit_goal, revenge_window_minutes = excluded.revenge_window_minutes, updated_utc = excluded.updated_utc";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$loss", settings.MaxDailyLoss.HasValue ? settings.MaxDailyLoss.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$goal", settings.DailyProfitGoal.HasValue ? settings.DailyProfitGoal.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$window", settings.RevengeWindowMinutes);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public void SaveMaeTargetSettings(Guid journalId, decimal? defaultPerContract, IReadOnlyDictionary<string, decimal> instrumentTargets)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        if (defaultPerContract is <= 0m)
            throw new ArgumentOutOfRangeException(nameof(defaultPerContract), "The default MAE target must be greater than zero.");

        var normalizedTargets = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in instrumentTargets)
        {
            var root = InstrumentCatalog.ExtractRoot(pair.Key);
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException("Each instrument override must include an instrument root.", nameof(instrumentTargets));
            if (pair.Value <= 0m)
                throw new ArgumentOutOfRangeException(nameof(instrumentTargets), "Instrument MAE targets must be greater than zero.");
            if (!normalizedTargets.TryAdd(root, pair.Value))
                throw new ArgumentException($"Instrument override {root} appears more than once.", nameof(instrumentTargets));
        }

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM journal_mae_targets WHERE journal_id = $journal";
            delete.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            delete.ExecuteNonQuery();
        }

        var savedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        if (defaultPerContract.HasValue)
            InsertMaeTarget(connection, transaction, journalId, string.Empty, defaultPerContract.Value, savedUtc);
        foreach (var pair in normalizedTargets.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            InsertMaeTarget(connection, transaction, journalId, pair.Key, pair.Value, savedUtc);
        transaction.Commit();
    }

    private static void InsertMaeTarget(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string instrument, decimal target, string savedUtc)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO journal_mae_targets (journal_id, instrument_code, target_per_contract, updated_utc) VALUES ($journal, $instrument, $target, $updated)";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$instrument", instrument);
        command.Parameters.AddWithValue("$target", NumberFormat.Decimal(target));
        command.Parameters.AddWithValue("$updated", savedUtc);
        command.ExecuteNonQuery();
    }

    public Journal? GetJournal(Guid journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {JournalColumns} FROM journals WHERE id = $id AND owner_user_id = $owner AND archived = 0";
        command.Parameters.AddWithValue("$id", journalId.ToString("D"));
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadJournal(reader) : null;
    }

    public bool SaveImportWatchDirectory(Guid journalId, string? directory, out string? conflictJournalName)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        conflictJournalName = null;
        var normalizedDirectory = string.IsNullOrWhiteSpace(directory) ? string.Empty : NormalizeImportWatchDirectory(directory);

        using var connection = OpenConnection();
        if (normalizedDirectory.Length > 0)
        {
            using var existing = connection.CreateCommand();
            existing.CommandText = "SELECT name FROM journals WHERE archived = 0 AND id <> $id AND import_watch_directory <> '' AND import_watch_directory = $directory COLLATE NOCASE LIMIT 1";
            existing.Parameters.AddWithValue("$id", journalId.ToString("D"));
            existing.Parameters.AddWithValue("$directory", normalizedDirectory);
            conflictJournalName = existing.ExecuteScalar() as string;
            if (conflictJournalName is not null) return false;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE journals SET import_watch_directory = $directory WHERE id = $id AND owner_user_id = $owner AND archived = 0";
        command.Parameters.AddWithValue("$directory", normalizedDirectory);
        command.Parameters.AddWithValue("$id", journalId.ToString("D"));
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        return command.ExecuteNonQuery() == 1;
    }

    public bool SaveImportWatchFile(Guid journalId, string? filePath, bool enabled)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var normalizedPath = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetFullPath(filePath.Trim());

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE journals SET import_watch_file = $path, import_watch_file_enabled = $enabled WHERE id = $id AND owner_user_id = $owner AND archived = 0";
        command.Parameters.AddWithValue("$path", normalizedPath);
        command.Parameters.AddWithValue("$enabled", enabled && normalizedPath.Length > 0 ? 1 : 0);
        command.Parameters.AddWithValue("$id", journalId.ToString("D"));
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<WatchedImportFileStatus> GetWatchedImportFileStatuses(Guid journalId, int limit = 25)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT journal_id, file_path, content_hash, status, message, updated_utc, import_batch_id FROM watched_import_files WHERE journal_id = $journal ORDER BY updated_utc DESC LIMIT $limit";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        using var reader = command.ExecuteReader();
        var statuses = new List<WatchedImportFileStatus>();
        while (reader.Read())
        {
            statuses.Add(new WatchedImportFileStatus
            {
                JournalId = Guid.Parse(reader.GetString(0)),
                FilePath = reader.GetString(1),
                ContentHash = reader.GetString(2),
                Status = reader.GetString(3),
                Message = reader.GetString(4),
                UpdatedUtc = ParseDate(reader.GetString(5)),
                ImportBatchId = reader.IsDBNull(6) ? null : Guid.Parse(reader.GetString(6))
            });
        }
        return statuses;
    }

    public WatchedImportFileStatus? GetWatchedImportFileStatus(Guid journalId, string filePath)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT journal_id, file_path, content_hash, status, message, updated_utc, import_batch_id FROM watched_import_files WHERE journal_id = $journal AND file_path = $path";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$path", Path.GetFullPath(filePath));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new WatchedImportFileStatus
            {
                JournalId = Guid.Parse(reader.GetString(0)), FilePath = reader.GetString(1), ContentHash = reader.GetString(2),
                Status = reader.GetString(3), Message = reader.GetString(4), UpdatedUtc = ParseDate(reader.GetString(5)),
                ImportBatchId = reader.IsDBNull(6) ? null : Guid.Parse(reader.GetString(6))
            }
            : null;
    }

    public void RecordWatchedImportFailure(WatchedImportRequest request, string message)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO watched_import_files (journal_id, file_path, content_hash, status, message, updated_utc, import_batch_id) VALUES ($journal, $path, $hash, 'failed', $message, $updated, NULL) ON CONFLICT(journal_id, file_path) DO UPDATE SET content_hash = excluded.content_hash, status = 'failed', message = excluded.message, updated_utc = excluded.updated_utc, import_batch_id = NULL";
        command.Parameters.AddWithValue("$journal", request.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$path", Path.GetFullPath(request.FilePath));
        command.Parameters.AddWithValue("$hash", request.ContentHash);
        command.Parameters.AddWithValue("$message", message.Length > 1000 ? message[..1000] : message);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static string NormalizeImportWatchDirectory(string directory)
    {
        var fullPath = Path.GetFullPath(directory.Trim());
        var root = Path.GetPathRoot(fullPath);
        return fullPath.Length > (root?.Length ?? 0) ? Path.TrimEndingDirectorySeparator(fullPath) : fullPath;
    }

    public IReadOnlyList<BrokerFeeProfile> GetBrokerFeeProfiles(Guid journalId, string? instrument = null)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var requestedInstrument = string.IsNullOrWhiteSpace(instrument) ? null : NormalizeBrokerFeeProfileInstrument(instrument);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {BrokerFeeProfileColumns} FROM broker_fee_profiles WHERE journal_id = $journal" +
            (requestedInstrument is null ? string.Empty : requestedInstrument == BrokerFeeProfileDraft.AllInstruments
                ? " AND instrument = '*'"
                : " AND (instrument = '*' OR instrument = $instrument)") +
            " ORDER BY CASE WHEN instrument = '*' THEN 0 ELSE 1 END, name, id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        if (requestedInstrument is not null && requestedInstrument != BrokerFeeProfileDraft.AllInstruments)
            command.Parameters.AddWithValue("$instrument", requestedInstrument);
        using var reader = command.ExecuteReader();
        var profiles = new List<BrokerFeeProfile>();
        while (reader.Read()) profiles.Add(ReadBrokerFeeProfile(reader));
        return profiles;
    }

    public BrokerFeeProfile? GetBrokerFeeProfile(Guid journalId, Guid profileId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {BrokerFeeProfileColumns} FROM broker_fee_profiles WHERE journal_id = $journal AND id = $id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBrokerFeeProfile(reader) : null;
    }

    public BrokerFeeProfile CreateBrokerFeeProfile(Guid journalId, BrokerFeeProfileDraft draft)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var normalized = NormalizeBrokerFeeProfileDraft(draft);
        var now = DateTimeOffset.UtcNow;
        var profile = new BrokerFeeProfile
        {
            Id = Guid.NewGuid(),
            JournalId = journalId,
            Name = normalized.Name,
            Instrument = normalized.Instrument,
            Notes = normalized.Notes,
            CommissionPerContractSide = normalized.CommissionPerContractSide,
            ExchangePerContractSide = normalized.ExchangePerContractSide,
            NfaPerContractSide = normalized.NfaPerContractSide,
            ClearingPerContractSide = normalized.ClearingPerContractSide,
            PlatformMonthly = normalized.PlatformMonthly,
            DataMonthly = normalized.DataMonthly,
            OtherMonthly = normalized.OtherMonthly,
            Revision = 1,
            CreatedUtc = now,
            UpdatedUtc = now
        };

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        EnsureBrokerFeeProfileNameAvailable(connection, transaction, journalId, profile.Name, profile.Instrument, null);
        InsertBrokerFeeProfile(connection, transaction, profile);
        InsertBrokerFeeProfileHistory(connection, transaction, profile, 1, "created", "{}", JsonSerializer.Serialize(profile), now);
        transaction.Commit();
        return profile;
    }

    public BrokerFeeProfileMutationResult UpdateBrokerFeeProfile(Guid journalId, Guid profileId, int expectedRevision, BrokerFeeProfileDraft draft)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var normalized = NormalizeBrokerFeeProfileDraft(draft);
        if (expectedRevision < 1) throw new ArgumentOutOfRangeException(nameof(expectedRevision), "The expected revision must be positive.");

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadBrokerFeeProfile(connection, transaction, journalId, profileId);
        if (current is null)
        {
            transaction.Rollback();
            return new BrokerFeeProfileMutationResult { NotFound = true };
        }
        if (current.Revision != expectedRevision)
        {
            transaction.Rollback();
            return new BrokerFeeProfileMutationResult { Conflict = true, Profile = current };
        }

        EnsureBrokerFeeProfileNameAvailable(connection, transaction, journalId, normalized.Name, normalized.Instrument, profileId);
        var now = DateTimeOffset.UtcNow;
        var updated = new BrokerFeeProfile
        {
            Id = current.Id,
            JournalId = current.JournalId,
            Name = normalized.Name,
            Instrument = normalized.Instrument,
            Notes = normalized.Notes,
            CommissionPerContractSide = normalized.CommissionPerContractSide,
            ExchangePerContractSide = normalized.ExchangePerContractSide,
            NfaPerContractSide = normalized.NfaPerContractSide,
            ClearingPerContractSide = normalized.ClearingPerContractSide,
            PlatformMonthly = normalized.PlatformMonthly,
            DataMonthly = normalized.DataMonthly,
            OtherMonthly = normalized.OtherMonthly,
            Revision = current.Revision + 1,
            CreatedUtc = current.CreatedUtc,
            UpdatedUtc = now
        };

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE broker_fee_profiles SET name = $name, instrument = $instrument, notes = $notes, commission_per_contract_side = $commission, exchange_per_contract_side = $exchange, nfa_fee_per_contract_side = $nfa, clearing_per_contract_side = $clearing, platform_monthly = $platform, data_monthly = $data, other_monthly = $other, revision = $revision, updated_utc = $updated WHERE id = $id AND journal_id = $journal AND revision = $expected";
            command.Parameters.AddWithValue("$name", updated.Name);
            command.Parameters.AddWithValue("$instrument", updated.Instrument);
            command.Parameters.AddWithValue("$notes", updated.Notes);
            AddNullable(command, "$commission", updated.CommissionPerContractSide);
            AddNullable(command, "$exchange", updated.ExchangePerContractSide);
            AddNullable(command, "$nfa", updated.NfaPerContractSide);
            AddNullable(command, "$clearing", updated.ClearingPerContractSide);
            AddNullable(command, "$platform", updated.PlatformMonthly);
            AddNullable(command, "$data", updated.DataMonthly);
            AddNullable(command, "$other", updated.OtherMonthly);
            command.Parameters.AddWithValue("$revision", updated.Revision);
            command.Parameters.AddWithValue("$updated", updated.UpdatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$id", profileId.ToString("D"));
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            command.Parameters.AddWithValue("$expected", expectedRevision);
            if (command.ExecuteNonQuery() != 1)
            {
                var latest = ReadBrokerFeeProfile(connection, transaction, journalId, profileId);
                transaction.Rollback();
                return new BrokerFeeProfileMutationResult { Conflict = true, Profile = latest };
            }
        }

        InsertBrokerFeeProfileHistory(connection, transaction, updated, updated.Revision, "updated", JsonSerializer.Serialize(current), JsonSerializer.Serialize(updated), now);
        transaction.Commit();
        return new BrokerFeeProfileMutationResult { Saved = true, Profile = updated };
    }

    public McpAccessToken CreateMcpAccessToken(string name, string tokenPrefix, string tokenHash, IReadOnlyCollection<Guid> journalIds, bool allowFeeProfileWrites = false)
    {
        var cleanName = string.IsNullOrWhiteSpace(name) ? "Local AI client" : name.Trim();
        if (cleanName.Length > 100) cleanName = cleanName[..100];
        var allowed = journalIds.Distinct().ToArray();
        if (allowed.Length == 0) throw new InvalidOperationException("Select at least one journal for the MCP token.");

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var journalId in allowed)
        {
            using var exists = connection.CreateCommand();
            exists.Transaction = transaction;
            exists.CommandText = "SELECT EXISTS (SELECT 1 FROM journals WHERE id = $id AND owner_user_id = $owner AND archived = 0)";
            exists.Parameters.AddWithValue("$id", journalId.ToString("D"));
            exists.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
            if (Convert.ToInt32(exists.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("One or more selected journals were not found.");
        }

        var id = Guid.NewGuid();
        var created = DateTimeOffset.UtcNow;
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO mcp_access_tokens (id, owner_user_id, name, token_prefix, token_hash, scopes, created_utc) VALUES ($id, $owner, $name, $prefix, $hash, $scopes, $created)";
            insert.Parameters.AddWithValue("$id", id.ToString("D"));
            insert.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
            insert.Parameters.AddWithValue("$name", cleanName);
            insert.Parameters.AddWithValue("$prefix", tokenPrefix);
            insert.Parameters.AddWithValue("$hash", tokenHash);
            insert.Parameters.AddWithValue("$scopes", allowFeeProfileWrites ? "read write" : "read");
            insert.Parameters.AddWithValue("$created", created.ToString("O", CultureInfo.InvariantCulture));
            insert.ExecuteNonQuery();
        }
        foreach (var journalId in allowed)
        {
            using var grant = connection.CreateCommand();
            grant.Transaction = transaction;
            grant.CommandText = "INSERT INTO mcp_token_journals (token_id, journal_id) VALUES ($token, $journal)";
            grant.Parameters.AddWithValue("$token", id.ToString("D"));
            grant.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            grant.ExecuteNonQuery();
        }
        transaction.Commit();
        return new McpAccessToken { Id = id, Name = cleanName, TokenPrefix = tokenPrefix, Scopes = allowFeeProfileWrites ? "read write" : "read", CreatedUtc = created, JournalIds = allowed };
    }

    public IReadOnlyList<McpAccessToken> GetMcpAccessTokens()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, token_prefix, scopes, created_utc, last_used_utc, revoked_utc FROM mcp_access_tokens WHERE owner_user_id = $owner ORDER BY created_utc DESC";
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        var tokens = new List<McpAccessToken>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) tokens.Add(ReadMcpAccessToken(reader));
        }
        return tokens.Select(token => WithJournalIds(token, ReadMcpTokenJournalIds(connection, token.Id))).ToArray();
    }

    public McpAccessToken? FindActiveMcpAccessToken(string tokenHash)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, token_prefix, scopes, created_utc, last_used_utc, revoked_utc FROM mcp_access_tokens WHERE token_hash = $hash AND revoked_utc IS NULL LIMIT 1";
        command.Parameters.AddWithValue("$hash", tokenHash);
        McpAccessToken? token;
        using (var reader = command.ExecuteReader()) token = reader.Read() ? ReadMcpAccessToken(reader) : null;
        if (token is null) return null;
        return WithJournalIds(token, ReadMcpTokenJournalIds(connection, token.Id));
    }

    public bool RevokeMcpAccessToken(Guid tokenId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE mcp_access_tokens SET revoked_utc = $revoked WHERE id = $id AND owner_user_id = $owner AND revoked_utc IS NULL";
        command.Parameters.AddWithValue("$revoked", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$id", tokenId.ToString("D"));
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        return command.ExecuteNonQuery() == 1;
    }

    public void RecordMcpAccessTokenUsed(Guid tokenId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var now = DateTimeOffset.UtcNow;
        command.CommandText = "UPDATE mcp_access_tokens SET last_used_utc = $now WHERE id = $id AND revoked_utc IS NULL AND (last_used_utc IS NULL OR last_used_utc < $cutoff)";
        command.Parameters.AddWithValue("$now", now.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$cutoff", now.AddMinutes(-5).ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$id", tokenId.ToString("D"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<Journal> GetJournalsForMcpToken(Guid tokenId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT j.id, j.name, j.execution_context, j.labels, j.description_lexical_state_json, j.timezone, j.currency, j.grouping_policy, j.starting_equity, j.import_watch_directory, j.created_utc, j.import_watch_file, j.import_watch_file_enabled FROM journals j JOIN mcp_token_journals g ON g.journal_id = j.id JOIN mcp_access_tokens t ON t.id = g.token_id WHERE t.id = $token AND t.revoked_utc IS NULL AND j.archived = 0 ORDER BY j.created_utc";
        command.Parameters.AddWithValue("$token", tokenId.ToString("D"));
        var journals = new List<Journal>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) journals.Add(ReadJournal(reader));
        return journals;
    }

    public Journal CreateJournal(string name, string executionContext, string labels, string timeZone, string currency, string groupingPolicy, decimal? startingEquity = null, string descriptionLexicalStateJson = "")
    {
        var journal = new Journal
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(name) ? "My futures journal" : name.Trim(),
            ExecutionContext = string.IsNullOrWhiteSpace(executionContext) ? "live" : executionContext.Trim().ToLowerInvariant(),
            Labels = labels?.Trim() ?? string.Empty,
            DescriptionLexicalStateJson = descriptionLexicalStateJson?.Trim() ?? string.Empty,
            TimeZone = string.IsNullOrWhiteSpace(timeZone) ? "UTC" : timeZone.Trim(),
            Currency = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant(),
            GroupingPolicy = string.IsNullOrWhiteSpace(groupingPolicy) ? "flat_to_flat" : groupingPolicy.Trim(),
            StartingEquity = startingEquity,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO journals (id, owner_user_id, name, execution_context, labels, description_lexical_state_json, timezone, currency, grouping_policy, starting_equity, created_utc) VALUES ($id, $owner, $name, $context, $labels, $description, $timezone, $currency, $grouping, $startingEquity, $created)";
        command.Parameters.AddWithValue("$id", journal.Id.ToString("D"));
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        command.Parameters.AddWithValue("$name", journal.Name);
        command.Parameters.AddWithValue("$context", journal.ExecutionContext);
        command.Parameters.AddWithValue("$labels", journal.Labels);
        command.Parameters.AddWithValue("$description", journal.DescriptionLexicalStateJson);
        command.Parameters.AddWithValue("$timezone", journal.TimeZone);
        command.Parameters.AddWithValue("$currency", journal.Currency);
        command.Parameters.AddWithValue("$grouping", journal.GroupingPolicy);
        AddNullable(command, "$startingEquity", journal.StartingEquity);
        command.Parameters.AddWithValue("$created", journal.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        return journal;
    }

    public void ArchiveJournal(Guid journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE journals SET archived = 1 WHERE id = $id AND owner_user_id = $owner";
        command.Parameters.AddWithValue("$id", journalId.ToString("D"));
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        command.ExecuteNonQuery();
    }

    public bool UpdateJournal(Guid journalId, string name, string executionContext, string labels, string timeZone, string currency, string groupingPolicy, decimal? startingEquity = null, string descriptionLexicalStateJson = "")
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE journals SET name = $name, execution_context = $context, labels = $labels, description_lexical_state_json = $description, timezone = $timezone, currency = $currency, grouping_policy = $grouping, starting_equity = $startingEquity WHERE id = $id AND owner_user_id = $owner AND archived = 0";
        command.Parameters.AddWithValue("$id", journalId.ToString("D"));
        command.Parameters.AddWithValue("$owner", TradeFoundryConstants.OwnerUserId);
        command.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(name) ? "My futures journal" : name.Trim());
        command.Parameters.AddWithValue("$context", string.IsNullOrWhiteSpace(executionContext) ? "live" : executionContext.Trim().ToLowerInvariant());
        command.Parameters.AddWithValue("$labels", labels?.Trim() ?? string.Empty);
        command.Parameters.AddWithValue("$description", descriptionLexicalStateJson?.Trim() ?? string.Empty);
        command.Parameters.AddWithValue("$timezone", string.IsNullOrWhiteSpace(timeZone) ? "UTC" : timeZone.Trim());
        command.Parameters.AddWithValue("$currency", string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("$grouping", string.IsNullOrWhiteSpace(groupingPolicy) ? "flat_to_flat" : groupingPolicy.Trim());
        AddNullable(command, "$startingEquity", startingEquity);
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<InstrumentDefinition> GetInstruments()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, code, default_commission, exchange_fee_per_contract, nfa_fee_per_contract, clearing_fee_per_contract, point_value, tick_size FROM instruments ORDER BY code";
        using var reader = command.ExecuteReader();
        var instruments = new List<InstrumentDefinition>();
        while (reader.Read())
        {
            instruments.Add(new InstrumentDefinition
            {
                Id = Guid.Parse(reader.GetString(0)),
                Code = reader.GetString(1),
                DefaultCommission = NullableDecimal(reader, 2),
                ExchangeFeePerContract = NullableDecimal(reader, 3),
                NfaFeePerContract = NullableDecimal(reader, 4),
                ClearingFeePerContract = NullableDecimal(reader, 5),
                PointValue = ParseDecimal(reader.GetString(6)),
                TickSize = ParseDecimal(reader.GetString(7))
            });
        }
        return instruments;
    }

    public IReadOnlyList<InstrumentMapping> GetInstrumentMappings(string? applicationKey = null)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var filter = string.IsNullOrWhiteSpace(applicationKey) ? string.Empty : " WHERE application_key = $application";
        command.CommandText = $"SELECT id, application_key, match_regex, instrument_code, commission_override, position FROM source_instrument_mappings{filter} ORDER BY application_key, position, id";
        if (!string.IsNullOrWhiteSpace(applicationKey)) command.Parameters.AddWithValue("$application", applicationKey.Trim());
        using var reader = command.ExecuteReader();
        var mappings = new List<InstrumentMapping>();
        while (reader.Read())
        {
            mappings.Add(new InstrumentMapping
            {
                Id = Guid.Parse(reader.GetString(0)),
                ApplicationKey = reader.GetString(1),
                MatchRegex = reader.GetString(2),
                InstrumentCode = reader.GetString(3),
                CommissionOverride = NullableDecimal(reader, 4),
                Position = reader.GetInt32(5)
            });
        }
        return mappings;
    }

    public InstrumentConfiguration GetInstrumentConfiguration() => new(GetInstruments(), GetInstrumentMappings());

    public bool SaveInstrument(Guid? instrumentId, string code, decimal? defaultCommission, decimal? exchangeFeePerContract, decimal? nfaFeePerContract, decimal? clearingFeePerContract, decimal pointValue, decimal tickSize)
    {
        code = InstrumentConfiguration.NormalizeCode(code);
        if (string.IsNullOrWhiteSpace(code) || code.Length > 32 || pointValue <= 0m || tickSize < 0m || defaultCommission is < 0m || exchangeFeePerContract is < 0m || nfaFeePerContract is < 0m || clearingFeePerContract is < 0m) return false;

        using var connection = OpenConnection();
        try
        {
            if (instrumentId.HasValue && instrumentId.Value != Guid.Empty)
            {
                using var update = connection.CreateCommand();
                update.CommandText = "UPDATE instruments SET code = $code, default_commission = $commission, exchange_fee_per_contract = $exchangeFee, nfa_fee_per_contract = $nfaFee, clearing_fee_per_contract = $clearingFee, point_value = $pointValue, tick_size = $tickSize WHERE id = $id";
                update.Parameters.AddWithValue("$id", instrumentId.Value.ToString("D"));
                update.Parameters.AddWithValue("$code", code);
                AddNullable(update, "$commission", defaultCommission);
                AddNullable(update, "$exchangeFee", exchangeFeePerContract);
                AddNullable(update, "$nfaFee", nfaFeePerContract);
                AddNullable(update, "$clearingFee", clearingFeePerContract);
                update.Parameters.AddWithValue("$pointValue", NumberFormat.Decimal(pointValue));
                update.Parameters.AddWithValue("$tickSize", NumberFormat.Decimal(tickSize));
                return update.ExecuteNonQuery() == 1;
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO instruments (id, code, default_commission, exchange_fee_per_contract, nfa_fee_per_contract, clearing_fee_per_contract, point_value, tick_size, created_utc) VALUES ($id, $code, $commission, $exchangeFee, $nfaFee, $clearingFee, $pointValue, $tickSize, $created)";
            insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            insert.Parameters.AddWithValue("$code", code);
            AddNullable(insert, "$commission", defaultCommission);
            AddNullable(insert, "$exchangeFee", exchangeFeePerContract);
            AddNullable(insert, "$nfaFee", nfaFeePerContract);
            AddNullable(insert, "$clearingFee", clearingFeePerContract);
            insert.Parameters.AddWithValue("$pointValue", NumberFormat.Decimal(pointValue));
            insert.Parameters.AddWithValue("$tickSize", NumberFormat.Decimal(tickSize));
            insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            return insert.ExecuteNonQuery() == 1;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return false;
        }
    }

    public bool DeleteInstrument(Guid instrumentId)
    {
        using var connection = OpenConnection();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM instruments WHERE id = $id";
            command.Parameters.AddWithValue("$id", instrumentId.ToString("D"));
            return command.ExecuteNonQuery() == 1;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return false;
        }
    }

    public bool SaveInstrumentMapping(Guid? mappingId, string applicationKey, string matchRegex, string instrumentCode, decimal? commissionOverride, int position)
    {
        applicationKey = (applicationKey ?? string.Empty).Trim().ToLowerInvariant();
        matchRegex = (matchRegex ?? string.Empty).Trim();
        instrumentCode = InstrumentConfiguration.NormalizeCode(instrumentCode);
        if (string.IsNullOrWhiteSpace(applicationKey) || string.IsNullOrWhiteSpace(matchRegex) || matchRegex.Length > 512 || commissionOverride is < 0m || position < 0) return false;
        if (!InstrumentConfiguration.IsValidMatchRegex(matchRegex)) return false;

        using var connection = OpenConnection();
        using (var instrument = connection.CreateCommand())
        {
            instrument.CommandText = "SELECT EXISTS (SELECT 1 FROM instruments WHERE code = $code)";
            instrument.Parameters.AddWithValue("$code", instrumentCode);
            if (Convert.ToInt32(instrument.ExecuteScalar(), CultureInfo.InvariantCulture) != 1) return false;
        }

        try
        {
            if (mappingId.HasValue && mappingId.Value != Guid.Empty)
            {
                using var update = connection.CreateCommand();
                update.CommandText = "UPDATE source_instrument_mappings SET application_key = $application, match_regex = $regex, instrument_code = $instrument, commission_override = $commission, position = $position WHERE id = $id";
                update.Parameters.AddWithValue("$id", mappingId.Value.ToString("D"));
                update.Parameters.AddWithValue("$application", applicationKey);
                update.Parameters.AddWithValue("$regex", matchRegex);
                update.Parameters.AddWithValue("$instrument", instrumentCode);
                AddNullable(update, "$commission", commissionOverride);
                update.Parameters.AddWithValue("$position", position);
                return update.ExecuteNonQuery() == 1;
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO source_instrument_mappings (id, application_key, match_regex, instrument_code, commission_override, position, created_utc) VALUES ($id, $application, $regex, $instrument, $commission, $position, $created)";
            insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            insert.Parameters.AddWithValue("$application", applicationKey);
            insert.Parameters.AddWithValue("$regex", matchRegex);
            insert.Parameters.AddWithValue("$instrument", instrumentCode);
            AddNullable(insert, "$commission", commissionOverride);
            insert.Parameters.AddWithValue("$position", position);
            insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            return insert.ExecuteNonQuery() == 1;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return false;
        }
    }

    public bool DeleteInstrumentMapping(Guid mappingId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM source_instrument_mappings WHERE id = $id";
        command.Parameters.AddWithValue("$id", mappingId.ToString("D"));
        return command.ExecuteNonQuery() == 1;
    }

    public JournalOverview GetOverview(Guid journalId) => GetOverview(journalId, null);

    /// <summary>Starting equity alone, for pages that have already loaded the trades and need nothing else from the overview.</summary>
    public decimal? GetStartingEquity(Guid journalId)
    {
        var journal = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        if (journal.StartingEquity.HasValue) return journal.StartingEquity;
        using var connection = OpenConnection();
        return ReadFirstAccountBalance(connection, journalId);
    }

    /// <summary>Overview metrics for the trades inside <paramref name="filter"/>; a null or inactive filter covers the whole journal.
    /// With <paramref name="includeDetailQueries"/> false only the aggregates and daily P&amp;L are read, for callers that need just the daily history.</summary>
    public JournalOverview GetOverview(Guid journalId, JournalFilter? filter, bool fullHistory = false, bool includeDetailQueries = true)
    {
        var journal = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var scope = filter is { IsActive: true } ? filter.Scope(journal.TimeZone) : null;
        var scopeSql = TradeScopeSql(scope);
        using var connection = OpenConnection();
        var startingEquity = journal.StartingEquity ?? ReadFirstAccountBalance(connection, journalId);

        decimal grossPnl;
        decimal netPnl;
        decimal points;
        decimal feeAdjustedPoints;
        decimal exchangeFees;
        decimal nfaFees;
        decimal clearingFees;
        decimal fees;
        decimal winningPnl;
        decimal losingPnl;
        int closedTradeCount;
        int openTradeCount;
        int winningTrades;
        int losingTrades;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT COALESCE(SUM(CAST(t.gross_pnl AS REAL)), 0), COALESCE(SUM({EffectiveNetPnlSql}), 0), COALESCE(SUM(CAST(t.gross_points AS REAL)), 0), COALESCE(SUM(CAST({EffectiveExchangeFeesSql} AS REAL)), 0), COALESCE(SUM(CAST({EffectiveNfaFeesSql} AS REAL)), 0), COALESCE(SUM(CAST({EffectiveClearingFeesSql} AS REAL)), 0), COALESCE(SUM(CAST({EffectiveFeesSql} AS REAL)), 0), COALESCE(SUM(CASE WHEN t.status = 'closed' AND {EffectiveNetPnlSql} > 0 THEN {EffectiveNetPnlSql} ELSE 0 END), 0), COALESCE(SUM(CASE WHEN t.status = 'closed' AND {EffectiveNetPnlSql} < 0 THEN {EffectiveNetPnlSql} ELSE 0 END), 0), SUM(CASE WHEN t.status = 'closed' THEN 1 ELSE 0 END), SUM(CASE WHEN t.status <> 'closed' THEN 1 ELSE 0 END), SUM(CASE WHEN t.status = 'closed' AND {EffectiveNetPnlSql} > 0 THEN 1 ELSE 0 END), SUM(CASE WHEN t.status = 'closed' AND {EffectiveNetPnlSql} < 0 THEN 1 ELSE 0 END) FROM {TradeFrom} WHERE t.journal_id = $journal{scopeSql}";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            AddTradeScopeParameters(command, scope);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("The journal metrics could not be read.");
            grossPnl = AggregateDecimal(reader, 0);
            netPnl = AggregateDecimal(reader, 1);
            points = AggregateDecimal(reader, 2);
            exchangeFees = AggregateDecimal(reader, 3);
            nfaFees = AggregateDecimal(reader, 4);
            clearingFees = AggregateDecimal(reader, 5);
            fees = AggregateDecimal(reader, 6);
            winningPnl = AggregateDecimal(reader, 7);
            losingPnl = Math.Abs(AggregateDecimal(reader, 8));
            closedTradeCount = AggregateInt(reader, 9);
            openTradeCount = AggregateInt(reader, 10);
            winningTrades = AggregateInt(reader, 11);
            losingTrades = AggregateInt(reader, 12);
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT COALESCE(SUM(CAST(t.gross_points AS REAL) - CASE WHEN CAST(t.point_value AS REAL) > 0 THEN ({EffectiveFeesSql}) / CAST(t.point_value AS REAL) ELSE 0 END), 0) FROM {TradeFrom} WHERE t.journal_id = $journal{scopeSql}";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            AddTradeScopeParameters(command, scope);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("The fee-adjusted points metric could not be read.");
            feeAdjustedPoints = AggregateDecimal(reader, 0);
        }

        var recentTrades = new List<Trade>();
        if (includeDetailQueries)
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT {TradeColumns} FROM {TradeFrom} WHERE t.journal_id = $journal{scopeSql} ORDER BY COALESCE(t.exit_utc, t.entry_utc) DESC, t.sequence DESC LIMIT 8";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            AddTradeScopeParameters(command, scope);
            using var reader = command.ExecuteReader();
            while (reader.Read()) recentTrades.Add(ReadTrade(reader));
        }

        var recentImports = new List<ImportBatch>();
        if (includeDetailQueries)
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT {ImportColumns} FROM import_batches WHERE journal_id = $journal ORDER BY imported_utc DESC LIMIT 8";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            using var reader = command.ExecuteReader();
            while (reader.Read()) recentImports.Add(ReadImport(reader));
        }

        var tradingDays = new HashSet<DateOnly>();
        if (includeDetailQueries)
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT DISTINCT t.entry_utc FROM trades t WHERE t.journal_id = $journal{scopeSql}";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            AddTradeScopeParameters(command, scope);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var localEntry = TimeZoneCatalog.Convert(ParseDate(reader.GetString(0)), journal.TimeZone);
                tradingDays.Add(DateOnly.FromDateTime(localEntry.DateTime));
            }
        }

        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (includeDetailQueries)
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT DISTINCT t.symbol FROM {TradeFrom} WHERE t.journal_id = $journal{scopeSql}";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            AddTradeScopeParameters(command, scope);
            using var reader = command.ExecuteReader();
            while (reader.Read()) symbols.Add(reader.GetString(0));
        }
        if (includeDetailQueries && scope is null) foreach (var symbol in GetFillSymbols(connection, journalId)) symbols.Add(symbol);

        var dailyPnl = new List<DailyPnl>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT substr(t.exit_utc, 1, 10), SUM({EffectiveNetPnlSql}), COUNT(*) FROM {TradeFrom} WHERE t.journal_id = $journal{scopeSql} AND t.exit_utc IS NOT NULL GROUP BY substr(t.exit_utc, 1, 10) ORDER BY substr(t.exit_utc, 1, 10) DESC{(fullHistory ? string.Empty : " LIMIT 180")}";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            AddTradeScopeParameters(command, scope);
            using var reader = command.ExecuteReader();
            while (reader.Read()) dailyPnl.Add(new DailyPnl { Date = DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture), NetPnl = AggregateDecimal(reader, 1), TradeCount = AggregateInt(reader, 2) });
        }
        dailyPnl.Reverse();

        var equity = new List<EquityPoint>();
        if (includeDetailQueries)
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"WITH running AS (SELECT t.id, t.exit_utc, t.sequence, {EffectiveNetPnlSql} AS trade_pnl, SUM({EffectiveNetPnlSql}) OVER (ORDER BY t.exit_utc, t.sequence, t.id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS cumulative_pnl FROM {TradeFrom} WHERE t.journal_id = $journal{scopeSql} AND t.exit_utc IS NOT NULL) SELECT exit_utc, cumulative_pnl, cumulative_pnl - trade_pnl FROM running ORDER BY exit_utc DESC, sequence DESC, id DESC{(fullHistory ? string.Empty : " LIMIT 180")}";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            AddTradeScopeParameters(command, scope);
            using var reader = command.ExecuteReader();
            while (reader.Read()) equity.Add(new EquityPoint { ExitUtc = ParseDate(reader.GetString(0)), CumulativePnl = AggregateDecimal(reader, 1), OpeningPnl = AggregateDecimal(reader, 2) });
        }
        equity.Reverse();

        EquityPoint? peakProfit = null;
        if (includeDetailQueries)
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"WITH running AS (SELECT t.id, COALESCE(t.exit_utc, t.entry_utc) AS occurred_utc, t.sequence, SUM({EffectiveNetPnlSql}) OVER (ORDER BY COALESCE(t.exit_utc, t.entry_utc), t.sequence, t.id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS cumulative_pnl FROM {TradeFrom} WHERE t.journal_id = $journal{scopeSql}) SELECT occurred_utc, cumulative_pnl FROM running ORDER BY cumulative_pnl DESC, occurred_utc DESC, sequence DESC, id DESC LIMIT 1";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            AddTradeScopeParameters(command, scope);
            using var reader = command.ExecuteReader();
            if (reader.Read()) peakProfit = new EquityPoint { ExitUtc = ParseDate(reader.GetString(0)), CumulativePnl = AggregateDecimal(reader, 1) };
        }

        var profitFactor = losingPnl == 0m ? (winningPnl > 0m ? decimal.MaxValue : 0m) : winningPnl / losingPnl;
        return new JournalOverview
        {
            Journal = journal,
            RecentTrades = recentTrades,
            RecentImports = recentImports,
            Symbols = symbols.OrderBy(x => x).ToArray(),
            DailyPnl = dailyPnl,
            Equity = equity,
            PeakProfit = peakProfit,
            NetPnl = netPnl,
            GrossPnl = grossPnl,
            Points = points,
            FeeAdjustedPoints = feeAdjustedPoints,
            ExchangeFees = exchangeFees,
            NfaFees = nfaFees,
            ClearingFees = clearingFees,
            Fees = fees,
            StartingEquity = startingEquity,
            ClosedTradeCount = closedTradeCount,
            OpenTradeCount = openTradeCount,
            TradingDays = tradingDays.Count,
            WinningTrades = winningTrades,
            LosingTrades = losingTrades,
            ProfitFactor = profitFactor
        };
    }

    public PagedResult<Trade> GetTrades(TradeQuery query)
    {
        _ = GetJournal(query.JournalId) ?? throw new InvalidOperationException("Journal was not found.");
        var pageSize = Math.Clamp(query.PageSize, 10, 100);
        var page = Math.Max(query.Page, 1);
        var filters = new List<string>();
        using var connection = OpenConnection();
        using var count = connection.CreateCommand();
        filters.Add("t.journal_id = $journal");
        count.Parameters.AddWithValue("$journal", query.JournalId.ToString("D"));
        AddTradeFilter(filters, count, query);
        count.CommandText = $"SELECT COUNT(*) FROM {TradeFrom} WHERE {string.Join(" AND ", filters)}";
        var totalCount = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);

        var sort = query.Sort switch
        {
            "entry_asc" => "t.entry_utc ASC, t.sequence ASC, t.id ASC",
            "pnl_desc" => $"{EffectiveNetPnlSql} DESC, t.entry_utc DESC, t.sequence DESC, t.id DESC",
            "pnl_asc" => $"{EffectiveNetPnlSql} ASC, t.entry_utc DESC, t.sequence DESC, t.id DESC",
            _ => "t.entry_utc DESC, t.sequence DESC, t.id DESC"
        };
        var trades = new List<Trade>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT {TradeColumns} FROM {TradeFrom} WHERE {string.Join(" AND ", filters)} ORDER BY {sort} LIMIT $limit OFFSET $offset";
            command.Parameters.AddWithValue("$journal", query.JournalId.ToString("D"));
            AddTradeFilter(new List<string>(), command, query);
            command.Parameters.AddWithValue("$limit", pageSize);
            command.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
            using var reader = command.ExecuteReader();
            while (reader.Read()) trades.Add(ReadTrade(reader));
        }
        return new PagedResult<Trade> { Items = trades, Page = page, PageSize = pageSize, TotalCount = totalCount };
    }

    public IReadOnlyList<Trade> GetAllTrades(Guid journalId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {TradeColumns} FROM {TradeFrom} WHERE t.journal_id = $journal ORDER BY COALESCE(t.exit_utc, t.entry_utc), t.sequence, t.id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var trades = new List<Trade>();
        while (reader.Read()) trades.Add(ReadTrade(reader));
        return trades;
    }

    public IReadOnlyDictionary<string, TradeReviewAnnotation> GetTradeReviewAnnotations(Guid journalId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        var annotations = new Dictionary<string, TradeReviewAnnotation>(StringComparer.Ordinal);
        foreach (var annotation in ReadTradeReviews(connection, null, journalId))
            annotations[annotation.ReviewKey] = annotation;

        // A source-removal tombstone has no active row, but its revision still
        // matters when a later import reintroduces the same stable review key.
        using (var history = connection.CreateCommand())
        {
            history.CommandText = "SELECT review_key, MAX(revision) FROM trade_review_history WHERE journal_id = $journal GROUP BY review_key";
            history.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            using var reader = history.ExecuteReader();
            while (reader.Read())
            {
                var reviewKey = reader.GetString(0);
                if (!annotations.ContainsKey(reviewKey))
                {
                    annotations[reviewKey] = EmptyTradeReview(journalId, reviewKey, reader.GetInt32(1));
                }
            }
        }

        return annotations;
    }

    public TradeReviewAnnotation? GetTradeReview(Guid journalId, string reviewKey)
    {
        if (string.IsNullOrWhiteSpace(reviewKey)) return null;
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        var tags = ReadReviewTags(connection, null, journalId, reviewKey);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT {TradeReviewColumns} FROM trade_review_annotations WHERE journal_id = $journal AND review_key = $reviewKey";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            command.Parameters.AddWithValue("$reviewKey", reviewKey);
            using var reader = command.ExecuteReader();
            if (reader.Read()) return ReadTradeReview(reader, tags);
        }

        using var history = connection.CreateCommand();
        history.CommandText = "SELECT MAX(revision) FROM trade_review_history WHERE journal_id = $journal AND review_key = $reviewKey";
        history.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        history.Parameters.AddWithValue("$reviewKey", reviewKey);
        var value = history.ExecuteScalar();
        return value is null or DBNull ? null : EmptyTradeReview(journalId, reviewKey, Convert.ToInt32(value, CultureInfo.InvariantCulture));
    }

    public IReadOnlyList<TradeReviewHistoryEntry> GetTradeReviewHistory(Guid journalId, string reviewKey)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, journal_id, review_key, revision, action, before_json, after_json, reason, created_utc FROM trade_review_history WHERE journal_id = $journal AND review_key = $reviewKey ORDER BY revision DESC, created_utc DESC";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$reviewKey", reviewKey);
        using var reader = command.ExecuteReader();
        var history = new List<TradeReviewHistoryEntry>();
        while (reader.Read()) history.Add(ReadTradeReviewHistory(reader));
        return history;
    }

    public TradeReviewSaveResult SaveTradeReview(Guid journalId, string reviewKey, TradeReviewPatch patch, string action = "saved") =>
        SaveTradeReview(journalId, reviewKey, patch, action, restoreTagsFrom: null);

    private TradeReviewSaveResult SaveTradeReview(Guid journalId, string reviewKey, TradeReviewPatch patch, string action, TradeReviewAnnotation? restoreTagsFrom)
    {
        if (string.IsNullOrWhiteSpace(reviewKey)) throw new ArgumentException("A review key is required.", nameof(reviewKey));
        if (patch.ExpectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(patch.ExpectedRevision));
        if (patch.ProcessRating is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(patch.ProcessRating), "Process rating must be between 1 and 5.");
        if (patch.PlannedRiskPoints is < 0m || patch.PlannedRiskCurrency is < 0m) throw new ArgumentOutOfRangeException(nameof(patch), "Planned risk cannot be negative.");
        if (patch.ExchangeFees is < 0m || patch.NfaFees is < 0m || patch.ClearingFees is < 0m) throw new ArgumentOutOfRangeException(nameof(patch), "Fee components cannot be negative.");
        if (patch.AllInCommission is < 0m) throw new ArgumentOutOfRangeException(nameof(patch.AllInCommission), "All-in commission cannot be negative.");
        if (!string.IsNullOrWhiteSpace(patch.PlanAdherence) && !new[] { "adhered", "partial", "broken" }.Contains(patch.PlanAdherence, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Plan adherence must be Adhered, Partial, or Broken.", nameof(patch));
        if (!TradeReviewChoices.IsEmotionalState(NormalizeChoice(patch.EmotionalState, upper: false)))
            throw new ArgumentException("Choose an emotional state from the list.", nameof(patch));
        if (!TradeReviewChoices.IsGrade(NormalizeChoice(patch.EntryGrade, upper: true)) || !TradeReviewChoices.IsGrade(NormalizeChoice(patch.ManagementGrade, upper: true)) || !TradeReviewChoices.IsGrade(NormalizeChoice(patch.ExitGrade, upper: true)))
            throw new ArgumentException("Entry, management, and exit grades must be A, B, C, or D.", nameof(patch));
        _ = GetTradeByReviewKey(journalId, reviewKey) ?? throw new InvalidOperationException("The trade for this review could not be found.");

        var normalized = NormalizeReviewPatch(patch);
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadTradeReviewOrHistoryRevision(connection, transaction, journalId, reviewKey);
        if (patch.ExpectedRevision != current.Revision)
        {
            InsertTradeReviewHistory(connection, transaction, journalId, reviewKey, current.Revision, "conflict", SerializeReview(current), JsonSerializer.Serialize(normalized), "Stale review revision.", DateTimeOffset.UtcNow);
            transaction.Commit();
            return new TradeReviewSaveResult { Conflict = true, Annotation = current };
        }

        var selected = restoreTagsFrom is null ? current.TagIds : RestoreTagSelection(connection, transaction, journalId, restoreTagsFrom);
        var catalog = ReadTagCatalog(connection, transaction, journalId);
        if (restoreTagsFrom is null && normalized.TagIds is { } requested)
            selected = ValidateSelection(catalog, ParseTagIds(requested), current.TagIds.ToHashSet(), TagTarget.Trade);

        var now = DateTimeOffset.UtcNow;
        var tags = selected.Select(id => catalog.Resolve(id)!).ToArray();
        var annotation = AnnotationFromPatch(journalId, reviewKey, current.Revision + 1, normalized, tags, now);
        WriteTradeReview(connection, transaction, annotation);
        WriteTagLinks(connection, transaction, catalog, selected, "trade_review_tags", "review_key", journalId, reviewKey);
        InsertTradeReviewHistory(connection, transaction, journalId, reviewKey, annotation.Revision, action, SerializeReview(current), SerializeReview(annotation), normalized.Reason, now);
        transaction.Commit();
        return new TradeReviewSaveResult { Saved = true, Annotation = annotation };
    }

    public TradeReviewSaveResult RevertTradeReview(Guid journalId, string reviewKey, int expectedRevision, int targetRevision, string reason = "Reverted review")
    {
        var target = GetTradeReviewHistory(journalId, reviewKey).FirstOrDefault(x => x.Revision == targetRevision && !x.Action.Equals("conflict", StringComparison.OrdinalIgnoreCase));
        if (target is null) throw new InvalidOperationException("The selected review history entry could not be found.");
        TradeReviewAnnotation restored;
        try
        {
            restored = string.IsNullOrWhiteSpace(target.AfterJson) || target.AfterJson == "{}"
                ? EmptyTradeReview(journalId, reviewKey)
                : JsonSerializer.Deserialize<TradeReviewAnnotation>(target.AfterJson) ?? EmptyTradeReview(journalId, reviewKey);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The selected review history entry is not readable.");
        }

        return SaveTradeReview(journalId, reviewKey, PatchFromAnnotation(restored, expectedRevision, reason), "reverted", restoreTagsFrom: restored);
    }

    private static void WriteTradeReview(SqliteConnection connection, SqliteTransaction transaction, TradeReviewAnnotation annotation)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO trade_review_annotations (id, journal_id, review_key, revision, review_note, setup, tags_json, planned_entry_price, planned_stop_price, planned_target_price, planned_risk_points, planned_risk_currency, exchange_fees, nfa_fees, clearing_fees, all_in_commission, plan_adherence, process_rating, mistakes, lessons, updated_utc, emotional_state, entry_grade, management_grade, exit_grade) VALUES ($id, $journal, $reviewKey, $revision, $note, $setup, $tags, $plannedEntry, $plannedStop, $plannedTarget, $riskPoints, $riskCurrency, $exchangeFees, $nfaFees, $clearingFees, $allInCommission, $adherence, $rating, $mistakes, $lessons, $updated, $emotion, $entryGrade, $managementGrade, $exitGrade) ON CONFLICT(journal_id, review_key) DO UPDATE SET revision = excluded.revision, review_note = excluded.review_note, setup = excluded.setup, tags_json = excluded.tags_json, planned_entry_price = excluded.planned_entry_price, planned_stop_price = excluded.planned_stop_price, planned_target_price = excluded.planned_target_price, planned_risk_points = excluded.planned_risk_points, planned_risk_currency = excluded.planned_risk_currency, exchange_fees = excluded.exchange_fees, nfa_fees = excluded.nfa_fees, clearing_fees = excluded.clearing_fees, all_in_commission = excluded.all_in_commission, plan_adherence = excluded.plan_adherence, process_rating = excluded.process_rating, mistakes = excluded.mistakes, lessons = excluded.lessons, updated_utc = excluded.updated_utc, emotional_state = excluded.emotional_state, entry_grade = excluded.entry_grade, management_grade = excluded.management_grade, exit_grade = excluded.exit_grade";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", annotation.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$reviewKey", annotation.ReviewKey);
        command.Parameters.AddWithValue("$revision", annotation.Revision);
        command.Parameters.AddWithValue("$note", annotation.ReviewNote);
        command.Parameters.AddWithValue("$setup", annotation.Setup);
        command.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(annotation.Tags));
        AddNullable(command, "$plannedEntry", annotation.PlannedEntryPrice);
        AddNullable(command, "$plannedStop", annotation.PlannedStopPrice);
        AddNullable(command, "$plannedTarget", annotation.PlannedTargetPrice);
        AddNullable(command, "$riskPoints", annotation.PlannedRiskPoints);
        AddNullable(command, "$riskCurrency", annotation.PlannedRiskCurrency);
        AddNullable(command, "$exchangeFees", annotation.ExchangeFees);
        AddNullable(command, "$nfaFees", annotation.NfaFees);
        AddNullable(command, "$clearingFees", annotation.ClearingFees);
        AddNullable(command, "$allInCommission", annotation.AllInCommission);
        command.Parameters.AddWithValue("$adherence", annotation.PlanAdherence);
        AddNullable(command, "$rating", annotation.ProcessRating);
        command.Parameters.AddWithValue("$mistakes", annotation.Mistakes);
        command.Parameters.AddWithValue("$lessons", annotation.Lessons);
        command.Parameters.AddWithValue("$updated", annotation.UpdatedUtc!.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$emotion", annotation.EmotionalState);
        command.Parameters.AddWithValue("$entryGrade", annotation.EntryGrade);
        command.Parameters.AddWithValue("$managementGrade", annotation.ManagementGrade);
        command.Parameters.AddWithValue("$exitGrade", annotation.ExitGrade);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<TradeReviewAttachment> GetTradeReviewAttachments(Guid journalId, string reviewKey)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, journal_id, review_key, storage_key, original_file_name, caption, content_type, length, created_utc FROM trade_review_attachments WHERE journal_id = $journal AND review_key = $reviewKey AND removed_utc IS NULL ORDER BY created_utc DESC";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$reviewKey", reviewKey);
        using var reader = command.ExecuteReader();
        var attachments = new List<TradeReviewAttachment>();
        while (reader.Read()) attachments.Add(ReadTradeReviewAttachment(reader));
        return attachments;
    }

    public TradeReviewAttachment? GetTradeReviewAttachment(Guid journalId, Guid attachmentId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, journal_id, review_key, storage_key, original_file_name, caption, content_type, length, created_utc FROM trade_review_attachments WHERE id = $id AND journal_id = $journal AND removed_utc IS NULL";
        command.Parameters.AddWithValue("$id", attachmentId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTradeReviewAttachment(reader) : null;
    }

    public DailyJournalEntry GetDailyJournal(Guid journalId, DateOnly date)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, journal_id, review_date, revision, editor_state_json, search_text, updated_utc FROM daily_review_journals WHERE journal_id = $journal AND review_date = $date";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? ReadDailyJournal(reader)
            : new DailyJournalEntry { JournalId = journalId, Date = date };
    }

    public DailyJournalImage AddDailyJournalImage(Guid journalId, DateOnly date, string storageKey, string originalFileName, string contentType, long length)
    {
        if (string.IsNullOrWhiteSpace(storageKey)) throw new ArgumentException("A storage key is required.", nameof(storageKey));
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var image = new DailyJournalImage
        {
            Id = Guid.NewGuid(),
            JournalId = journalId,
            Date = date,
            StorageKey = storageKey,
            OriginalFileName = originalFileName,
            ContentType = contentType,
            Length = length,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO daily_journal_images (id, journal_id, review_date, storage_key, original_file_name, content_type, length, created_utc) VALUES ($id, $journal, $date, $storageKey, $fileName, $contentType, $length, $created)";
        command.Parameters.AddWithValue("$id", image.Id.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$storageKey", image.StorageKey);
        command.Parameters.AddWithValue("$fileName", image.OriginalFileName);
        command.Parameters.AddWithValue("$contentType", image.ContentType);
        command.Parameters.AddWithValue("$length", image.Length);
        command.Parameters.AddWithValue("$created", image.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        return image;
    }

    public DailyJournalImage? GetDailyJournalImage(Guid journalId, DateOnly date, Guid imageId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, journal_id, review_date, storage_key, original_file_name, content_type, length, created_utc FROM daily_journal_images WHERE id = $id AND journal_id = $journal AND review_date = $date";
        command.Parameters.AddWithValue("$id", imageId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadDailyJournalImage(reader) : null;
    }

    public IReadOnlySet<DateOnly> GetDailyJournalEntryDates(Guid journalId, IEnumerable<DateOnly> dates)
    {
        var requestedDates = dates.Distinct().ToArray();
        var result = new HashSet<DateOnly>();
        if (requestedDates.Length == 0) return result;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var parameters = requestedDates.Select((date, index) =>
        {
            var parameter = $"$date{index}";
            command.Parameters.AddWithValue(parameter, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            return parameter;
        }).ToArray();
        command.CommandText = $"SELECT review_date FROM daily_review_journals WHERE journal_id = $journal AND review_date IN ({string.Join(", ", parameters)}) AND TRIM(COALESCE(search_text, '')) <> ''";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture));
        return result;
    }

    public DailyJournalEntriesPage GetDailyJournalEntries(Guid journalId, DateOnly excludeDate, DateOnly? beforeDate = null, int limit = 20)
        => GetDailyJournalEntries(journalId, excludeDate, beforeDate, limit, null);

    /// <summary>Daily journal entries before <paramref name="beforeDate"/>, newest first, optionally on or after <paramref name="fromDate"/>.</summary>
    public DailyJournalEntriesPage GetDailyJournalEntries(Guid journalId, DateOnly excludeDate, DateOnly? beforeDate, int limit, DateOnly? fromDate)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var pageSize = Math.Clamp(limit, 1, 50);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var beforeFilter = (beforeDate.HasValue ? " AND review_date < $before" : string.Empty) + (fromDate.HasValue ? " AND review_date >= $from" : string.Empty);
        command.CommandText = $"SELECT id, journal_id, review_date, revision, editor_state_json, search_text, updated_utc FROM daily_review_journals WHERE journal_id = $journal AND review_date <> $exclude AND TRIM(COALESCE(search_text, '')) <> ''{beforeFilter} ORDER BY review_date DESC LIMIT $limit";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$exclude", excludeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (beforeDate.HasValue) command.Parameters.AddWithValue("$before", beforeDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (fromDate.HasValue) command.Parameters.AddWithValue("$from", fromDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$limit", pageSize + 1);

        var entries = new List<DailyJournalEntry>(pageSize + 1);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) entries.Add(ReadDailyJournal(reader));
        }

        var hasMore = entries.Count > pageSize;
        if (hasMore) entries.RemoveAt(entries.Count - 1);
        return new DailyJournalEntriesPage { Entries = entries, HasMore = hasMore };
    }

    public DailyJournalSaveResult SaveDailyJournal(Guid journalId, DateOnly date, string? text, int expectedRevision, string action = "saved")
    {
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");

        var normalizedText = text?.Trim() ?? string.Empty;
        if (normalizedText.Length > 64000)
            throw new ArgumentException("Daily journal content is too long.", nameof(text));
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var current = ReadDailyJournalOrDefault(connection, transaction, journalId, date);
        if (current.Revision != expectedRevision)
        {
            InsertDailyJournalHistory(connection, transaction, journalId, date, current.Revision, "conflict", JsonSerializer.Serialize(current), JsonSerializer.Serialize(new { text = normalizedText }), "Stale daily journal revision.", DateTimeOffset.UtcNow);
            transaction.Commit();
            return new DailyJournalSaveResult { Conflict = true, Entry = current };
        }

        var now = DateTimeOffset.UtcNow;
        var searchText = LexicalPlainText.Extract(normalizedText);
        var entry = new DailyJournalEntry
        {
            JournalId = journalId,
            Date = date,
            Revision = current.Revision + 1,
            Text = normalizedText,
            UpdatedUtc = now
        };
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO daily_review_journals (id, journal_id, review_date, revision, editor_state_json, search_text, updated_utc) VALUES ($id, $journal, $date, $revision, $text, $searchText, $updated) ON CONFLICT(journal_id, review_date) DO UPDATE SET revision = excluded.revision, editor_state_json = excluded.editor_state_json, search_text = excluded.search_text, updated_utc = excluded.updated_utc";
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$revision", entry.Revision);
            command.Parameters.AddWithValue("$text", entry.Text);
            command.Parameters.AddWithValue("$searchText", searchText);
            command.Parameters.AddWithValue("$updated", now.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }

        InsertDailyJournalHistory(connection, transaction, journalId, date, entry.Revision, action, JsonSerializer.Serialize(current), JsonSerializer.Serialize(entry), TrimTo(action, 500), now);
        transaction.Commit();
        return new DailyJournalSaveResult { Saved = true, Entry = entry };
    }

    public IReadOnlyList<DailyJournalSearchHit> SearchDailyJournalEntries(Guid journalId, string query, int limit = 6)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var terms = SearchTerms(query);
        if (terms.Length == 0) return Array.Empty<DailyJournalSearchHit>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var catalog = ReadTagCatalog(connection, null, journalId);
        Dictionary<string, string> tagNames;
        using (var linkCommand = TagSql(connection, null, "SELECT review_date, tag_id FROM daily_tag_links WHERE journal_id = $journal ORDER BY position, tag_id", ("$journal", journalId)))
            tagNames = ReadResolvedLinks(linkCommand, catalog, value => value).ToDictionary(item => item.Key, item => string.Join(", ", item.Value.Select(tag => tag.Name)), StringComparer.Ordinal);
        connection.CreateFunction("day_tag_names", (string? date) => date is null ? string.Empty : tagNames.GetValueOrDefault(date, string.Empty));
        const string dayText = "TRIM(COALESCE(j.search_text, '') || ' ' || day_tag_names(d.review_date))";
        var filters = new List<string> { $"{dayText} <> ''" };
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        AddPaletteSearchTerms(filters, command, dayText, terms);
        command.CommandText = $"SELECT d.review_date, {dayText} FROM (SELECT review_date FROM daily_review_journals WHERE journal_id = $journal UNION SELECT review_date FROM daily_tag_links WHERE journal_id = $journal) d LEFT JOIN daily_review_journals j ON j.journal_id = $journal AND j.review_date = d.review_date WHERE {string.Join(" AND ", filters)} ORDER BY d.review_date DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10));

        var results = new List<DailyJournalSearchHit>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new DailyJournalSearchHit(
                DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture),
                reader.IsDBNull(1) ? string.Empty : reader.GetString(1)));
        }
        return results;
    }

    public IReadOnlyList<TradeReviewSearchHit> SearchTradeReviewNotes(Guid journalId, string query, int limit = 6)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        var terms = SearchTerms(query);
        if (terms.Length == 0) return Array.Empty<TradeReviewSearchHit>();

        const string annotationText = "COALESCE(lexical_plain_text(r.review_note), '') || ' ' || COALESCE(r.setup, '') || ' ' || review_tag_names(t.review_key) || ' ' || COALESCE(r.plan_adherence, '') || ' ' || COALESCE(r.mistakes, '') || ' ' || COALESCE(r.lessons, '')";
        var searchableText = $"COALESCE(t.symbol, '') || ' ' || COALESCE(t.instrument, '') || ' ' || COALESCE(t.note, '') || ' ' || {annotationText}";
        var hasNote = $"TRIM(COALESCE(t.note, '') || ' ' || {annotationText}) <> ''";

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var filters = new List<string> { "t.journal_id = $journal", hasNote };
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        connection.CreateFunction("lexical_plain_text", (string? value) => LexicalPlainText.Extract(value));
        var tagNames = ReadReviewTags(connection, null, journalId).ToDictionary(item => item.Key, item => string.Join(", ", item.Value.Select(tag => tag.Name)), StringComparer.Ordinal);
        connection.CreateFunction("review_tag_names", (string? key) => key is null ? string.Empty : tagNames.GetValueOrDefault(key, string.Empty));
        AddPaletteSearchTerms(filters, command, searchableText, terms);
        command.CommandText = $"SELECT t.review_key, t.symbol, t.instrument, t.status, t.entry_utc, t.exit_utc, t.note, r.review_note, r.setup, review_tag_names(t.review_key), r.plan_adherence, r.mistakes, r.lessons FROM {TradeFrom} WHERE {string.Join(" AND ", filters)} ORDER BY COALESCE(r.updated_utc, t.entry_utc) DESC, t.entry_utc DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 10));

        var results = new List<TradeReviewSearchHit>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var entryUtc = ParseDate(reader.GetString(4));
            DateTimeOffset? exitUtc = reader.IsDBNull(5) ? null : ParseDate(reader.GetString(5));
            var noteParts = new[]
            {
                LexicalPlainText.Extract(StringOrEmpty(reader, 7)),
                StringOrEmpty(reader, 8),
                StringOrEmpty(reader, 9),
                StringOrEmpty(reader, 10),
                StringOrEmpty(reader, 11),
                StringOrEmpty(reader, 12),
                StringOrEmpty(reader, 6)
            };
            results.Add(new TradeReviewSearchHit(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                entryUtc,
                exitUtc,
                string.Join(" · ", noteParts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.Trim()))));
        }
        return results;
    }

    public TradeReviewAttachment AddTradeReviewAttachment(Guid journalId, string reviewKey, string storageKey, string originalFileName, string contentType, long length, string? caption = null)
    {
        if (string.IsNullOrWhiteSpace(reviewKey)) throw new ArgumentException("A review key is required.", nameof(reviewKey));
        if (string.IsNullOrWhiteSpace(storageKey)) throw new ArgumentException("A storage key is required.", nameof(storageKey));
        _ = GetTradeByReviewKey(journalId, reviewKey) ?? throw new InvalidOperationException("The trade for this review could not be found.");
        var attachment = new TradeReviewAttachment
        {
            Id = Guid.NewGuid(), JournalId = journalId, ReviewKey = reviewKey, StorageKey = storageKey,
            OriginalFileName = originalFileName, Caption = TrimTo(caption, 500), ContentType = contentType, Length = length, CreatedUtc = DateTimeOffset.UtcNow
        };
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO trade_review_attachments (id, journal_id, review_key, storage_key, original_file_name, caption, content_type, length, created_utc, removed_utc) VALUES ($id, $journal, $reviewKey, $storageKey, $fileName, $caption, $contentType, $length, $created, NULL)";
        command.Parameters.AddWithValue("$id", attachment.Id.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$reviewKey", reviewKey);
        command.Parameters.AddWithValue("$storageKey", storageKey);
        command.Parameters.AddWithValue("$fileName", attachment.OriginalFileName);
        command.Parameters.AddWithValue("$caption", attachment.Caption);
        command.Parameters.AddWithValue("$contentType", attachment.ContentType);
        command.Parameters.AddWithValue("$length", attachment.Length);
        command.Parameters.AddWithValue("$created", attachment.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        return attachment;
    }

    public TradeReviewAttachment? RemoveTradeReviewAttachment(Guid journalId, Guid attachmentId)
    {
        var attachment = GetTradeReviewAttachment(journalId, attachmentId);
        if (attachment is null) return null;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE trade_review_attachments SET removed_utc = $removed WHERE id = $id AND journal_id = $journal AND removed_utc IS NULL";
        command.Parameters.AddWithValue("$removed", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$id", attachmentId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.ExecuteNonQuery();
        return attachment;
    }

    public TradeReviewAttachment? UpdateTradeReviewAttachmentCaption(Guid journalId, string reviewKey, Guid attachmentId, string? caption)
    {
        var attachment = GetTradeReviewAttachment(journalId, attachmentId);
        if (attachment is null || !string.Equals(attachment.ReviewKey, reviewKey, StringComparison.Ordinal)) return null;

        using (var connection = OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE trade_review_attachments SET caption = $caption WHERE id = $id AND journal_id = $journal AND review_key = $reviewKey AND removed_utc IS NULL";
            command.Parameters.AddWithValue("$caption", TrimTo(caption, 500));
            command.Parameters.AddWithValue("$id", attachmentId.ToString("D"));
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            command.Parameters.AddWithValue("$reviewKey", reviewKey);
            command.ExecuteNonQuery();
        }
        return GetTradeReviewAttachment(journalId, attachmentId);
    }

    public IReadOnlyList<OrderEvent> GetOrderEvents(Guid journalId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {OrderEventColumns} FROM order_events WHERE journal_id = $journal ORDER BY account, symbol, event_utc, row_number, id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var events = new List<OrderEvent>();
        while (reader.Read()) events.Add(ReadOrderEvent(reader));
        return events;
    }

    /// <summary>Changes whenever an import adds or removes order events, so caches built from them know to rebuild.</summary>
    public long OrderEventsVersion => Interlocked.Read(ref _orderEventsVersion);

    private void OrderEventsChanged() => Interlocked.Increment(ref _orderEventsVersion);

    /// <summary>Only the fields order-lifecycle statistics read, which loads far faster than full order events.</summary>
    public IReadOnlyList<OrderLifecycleEvent> GetOrderLifecycleEvents(Guid journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT account, symbol, internal_order_id, source_key, event_utc, row_number, order_status, order_action_source FROM order_events WHERE journal_id = $journal ORDER BY account, symbol, internal_order_id, event_utc, row_number";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var events = new List<OrderLifecycleEvent>();
        while (reader.Read())
        {
            events.Add(new OrderLifecycleEvent(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                ParseDate(reader.GetString(4)), reader.GetInt32(5), reader.GetString(6), reader.GetString(7)));
        }
        return events;
    }

    /// <summary>Whether any order events are stored, without loading them.</summary>
    public bool HasOrderEvents(Guid journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM order_events WHERE journal_id = $journal)";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Whether any benchmark points are stored, without loading them.</summary>
    public bool HasBenchmarkPoints(Guid journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM benchmark_points WHERE journal_id = $journal)";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    public IReadOnlyList<AccountBalanceEvent> GetAccountBalanceEvents(Guid journalId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {AccountBalanceColumns} FROM account_balance_events WHERE journal_id = $journal ORDER BY event_utc, row_number, id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var events = new List<AccountBalanceEvent>();
        while (reader.Read()) events.Add(ReadAccountBalanceEvent(reader));
        return events;
    }

    public IReadOnlyList<AccountTransaction> GetAccountTransactions(Guid journalId, bool includeDeleted = false)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {AccountTransactionColumns} FROM account_transactions WHERE journal_id = $journal {(includeDeleted ? string.Empty : "AND deleted_utc IS NULL")} ORDER BY effective_utc, created_utc, id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var transactions = new List<AccountTransaction>();
        while (reader.Read()) transactions.Add(ReadAccountTransaction(reader));
        return transactions;
    }

    public AccountTransaction? GetAccountTransaction(Guid journalId, Guid transactionId, bool includeDeleted = false)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {AccountTransactionColumns} FROM account_transactions WHERE journal_id = $journal AND id = $id {(includeDeleted ? string.Empty : "AND deleted_utc IS NULL")}";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$id", transactionId.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadAccountTransaction(reader) : null;
    }

    public IReadOnlyList<AccountTransactionHistoryEntry> GetAccountTransactionHistory(Guid journalId, Guid transactionId)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {AccountTransactionHistoryColumns} FROM account_transaction_history WHERE journal_id = $journal AND transaction_id = $transaction ORDER BY revision DESC, created_utc DESC, id DESC";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$transaction", transactionId.ToString("D"));
        using var reader = command.ExecuteReader();
        var history = new List<AccountTransactionHistoryEntry>();
        while (reader.Read()) history.Add(ReadAccountTransactionHistory(reader));
        return history;
    }

    public AccountTransaction CreateAccountTransaction(Guid journalId, AccountTransactionDraft draft)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        ValidateAccountTransactionDraft(draft);

        var now = DateTimeOffset.UtcNow;
        var transaction = new AccountTransaction
        {
            Id = Guid.NewGuid(),
            JournalId = journalId,
            Type = draft.Type,
            EffectiveUtc = draft.EffectiveUtc.ToUniversalTime(),
            Amount = draft.Amount,
            Note = draft.Note?.Trim() ?? string.Empty,
            Revision = 1,
            CreatedUtc = now,
            UpdatedUtc = now
        };

        using var connection = OpenConnection();
        using var dbTransaction = connection.BeginTransaction();
        InsertAccountTransaction(connection, dbTransaction, transaction);
        InsertAccountTransactionHistory(connection, dbTransaction, transaction, 1, "created", "{}", JsonSerializer.Serialize(transaction), now);
        dbTransaction.Commit();
        return transaction;
    }

    public AccountTransactionMutationResult UpdateAccountTransaction(Guid journalId, Guid transactionId, int expectedRevision, AccountTransactionDraft draft)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        ValidateAccountTransactionDraft(draft);

        using var connection = OpenConnection();
        using var dbTransaction = connection.BeginTransaction();
        var current = ReadAccountTransaction(connection, dbTransaction, journalId, transactionId, includeDeleted: false);
        if (current is null)
        {
            dbTransaction.Rollback();
            return new AccountTransactionMutationResult { NotFound = true };
        }
        if (current.Revision != expectedRevision)
        {
            dbTransaction.Rollback();
            return new AccountTransactionMutationResult { Conflict = true, Transaction = current };
        }

        var now = DateTimeOffset.UtcNow;
        var updated = new AccountTransaction
        {
            Id = current.Id,
            JournalId = current.JournalId,
            Type = draft.Type,
            EffectiveUtc = draft.EffectiveUtc.ToUniversalTime(),
            Amount = draft.Amount,
            Note = draft.Note?.Trim() ?? string.Empty,
            Revision = current.Revision + 1,
            CreatedUtc = current.CreatedUtc,
            UpdatedUtc = now
        };

        using (var command = connection.CreateCommand())
        {
            command.Transaction = dbTransaction;
            command.CommandText = "UPDATE account_transactions SET transaction_type = $type, effective_utc = $effective, amount = $amount, note = $note, revision = $revision, updated_utc = $updated WHERE id = $id AND journal_id = $journal AND revision = $expected AND deleted_utc IS NULL";
            command.Parameters.AddWithValue("$type", AccountTransactionTypeValue(updated.Type));
            command.Parameters.AddWithValue("$effective", updated.EffectiveUtc.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$amount", NumberFormat.Decimal(updated.Amount));
            command.Parameters.AddWithValue("$note", updated.Note);
            command.Parameters.AddWithValue("$revision", updated.Revision);
            command.Parameters.AddWithValue("$updated", updated.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$id", transactionId.ToString("D"));
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            command.Parameters.AddWithValue("$expected", expectedRevision);
            if (command.ExecuteNonQuery() != 1)
            {
                var latest = ReadAccountTransaction(connection, dbTransaction, journalId, transactionId, includeDeleted: false);
                dbTransaction.Rollback();
                return new AccountTransactionMutationResult { Conflict = true, Transaction = latest };
            }
        }

        InsertAccountTransactionHistory(connection, dbTransaction, updated, updated.Revision, "updated", JsonSerializer.Serialize(current), JsonSerializer.Serialize(updated), now);
        dbTransaction.Commit();
        return new AccountTransactionMutationResult { Saved = true, Transaction = updated };
    }

    public AccountTransactionMutationResult DeleteAccountTransaction(Guid journalId, Guid transactionId, int expectedRevision)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");

        using var connection = OpenConnection();
        using var dbTransaction = connection.BeginTransaction();
        var current = ReadAccountTransaction(connection, dbTransaction, journalId, transactionId, includeDeleted: false);
        if (current is null)
        {
            dbTransaction.Rollback();
            return new AccountTransactionMutationResult { NotFound = true };
        }
        if (current.Revision != expectedRevision)
        {
            dbTransaction.Rollback();
            return new AccountTransactionMutationResult { Conflict = true, Transaction = current };
        }

        var now = DateTimeOffset.UtcNow;
        var deleted = new AccountTransaction
        {
            Id = current.Id,
            JournalId = current.JournalId,
            Type = current.Type,
            EffectiveUtc = current.EffectiveUtc,
            Amount = current.Amount,
            Note = current.Note,
            Revision = current.Revision + 1,
            CreatedUtc = current.CreatedUtc,
            UpdatedUtc = now,
            DeletedUtc = now
        };

        using (var command = connection.CreateCommand())
        {
            command.Transaction = dbTransaction;
            command.CommandText = "UPDATE account_transactions SET revision = $revision, updated_utc = $updated, deleted_utc = $deleted WHERE id = $id AND journal_id = $journal AND revision = $expected AND deleted_utc IS NULL";
            command.Parameters.AddWithValue("$revision", deleted.Revision);
            command.Parameters.AddWithValue("$updated", deleted.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$deleted", deleted.DeletedUtc.Value.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$id", transactionId.ToString("D"));
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            command.Parameters.AddWithValue("$expected", expectedRevision);
            if (command.ExecuteNonQuery() != 1)
            {
                var latest = ReadAccountTransaction(connection, dbTransaction, journalId, transactionId, includeDeleted: false);
                dbTransaction.Rollback();
                return new AccountTransactionMutationResult { Conflict = true, Transaction = latest };
            }
        }

        InsertAccountTransactionHistory(connection, dbTransaction, deleted, deleted.Revision, "deleted", JsonSerializer.Serialize(current), JsonSerializer.Serialize(deleted), now);
        dbTransaction.Commit();
        return new AccountTransactionMutationResult { Saved = true, Transaction = deleted };
    }

    public IReadOnlyList<BenchmarkPoint> GetBenchmarkPoints(Guid journalId, string? symbol = null)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT p.id, p.journal_id, p.import_batch_id, p.series_id, p.source_type, p.source_key, s.symbol, s.provider, p.event_utc, p.value, p.source_time_text, p.row_number FROM benchmark_points p JOIN benchmark_series s ON s.id = p.series_id WHERE p.journal_id = $journal" + (string.IsNullOrWhiteSpace(symbol) ? string.Empty : " AND s.symbol = $symbol") + " ORDER BY s.symbol, p.event_utc, p.row_number, p.id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        if (!string.IsNullOrWhiteSpace(symbol)) command.Parameters.AddWithValue("$symbol", symbol.Trim());
        using var reader = command.ExecuteReader();
        var points = new List<BenchmarkPoint>();
        while (reader.Read()) points.Add(ReadBenchmarkPoint(reader));
        return points
            .GroupBy(x => x.Symbol, StringComparer.OrdinalIgnoreCase)
            .SelectMany(symbolGroup => symbolGroup
                .GroupBy(x => x.SeriesId)
                .OrderBy(seriesGroup => seriesGroup.Any(x => x.Provider.Equals(TradeFoundryConstants.YahooFinanceBenchmarkSource, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
                .ThenBy(seriesGroup => seriesGroup.Min(x => x.EventUtc))
                .First())
            .OrderBy(x => x.Symbol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.EventUtc)
            .ThenBy(x => x.RowNumber)
            .ThenBy(x => x.Id)
            .ToArray();
    }

    public BenchmarkSeriesStatus? GetBenchmarkSeriesStatus(Guid journalId, string? symbol = null, string? provider = null)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT s.id, s.journal_id, s.symbol, s.interval, s.provider, s.source_url, s.created_utc, s.last_fetched_utc, s.last_attempted_utc, s.requested_start, s.requested_end, s.last_error, COUNT(p.id), MIN(p.event_utc), MAX(p.event_utc) FROM benchmark_series s LEFT JOIN benchmark_points p ON p.series_id = s.id WHERE s.journal_id = $journal" + (string.IsNullOrWhiteSpace(symbol) ? string.Empty : " AND s.symbol = $symbol") + (string.IsNullOrWhiteSpace(provider) ? string.Empty : " AND s.provider = $provider") + " GROUP BY s.id, s.journal_id, s.symbol, s.interval, s.provider, s.source_url, s.created_utc, s.last_fetched_utc, s.last_attempted_utc, s.requested_start, s.requested_end, s.last_error ORDER BY CASE WHEN COUNT(p.id) > 0 THEN 0 ELSE 1 END, CASE WHEN s.provider = $automaticProvider THEN 0 ELSE 1 END, s.created_utc DESC LIMIT 1";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$automaticProvider", TradeFoundryConstants.YahooFinanceBenchmarkSource);
        if (!string.IsNullOrWhiteSpace(symbol)) command.Parameters.AddWithValue("$symbol", symbol.Trim());
        if (!string.IsNullOrWhiteSpace(provider)) command.Parameters.AddWithValue("$provider", provider.Trim());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBenchmarkSeriesStatus(reader) : null;
    }

    public int StoreDownloadedBenchmark(Guid journalId, string symbol, string provider, string sourceUrl, DateOnly requestedStart, DateOnly requestedEnd, DateTimeOffset fetchedUtc, IReadOnlyList<BenchmarkDownloadPoint> points)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        if (points.Count == 0) return 0;

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var seriesId = EnsureDownloadedBenchmarkSeries(connection, transaction, journalId, symbol, provider, sourceUrl);
        var stored = 0;
        var rowNumber = 0;
        foreach (var point in points.OrderBy(x => x.EventUtc))
        {
            if (point.Value <= 0m) continue;
            rowNumber++;
            var sourceKey = $"{provider}\u001f{symbol}\u001f{DateOnly.FromDateTime(point.EventUtc.UtcDateTime.Date):yyyy-MM-dd}";
            var eventUtc = point.EventUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

            using (var removeMovedPoint = connection.CreateCommand())
            {
                removeMovedPoint.Transaction = transaction;
                removeMovedPoint.CommandText = "DELETE FROM benchmark_points WHERE series_id = $series AND source_key = $key AND event_utc <> $event";
                removeMovedPoint.Parameters.AddWithValue("$series", seriesId);
                removeMovedPoint.Parameters.AddWithValue("$key", sourceKey);
                removeMovedPoint.Parameters.AddWithValue("$event", eventUtc);
                removeMovedPoint.ExecuteNonQuery();
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT OR IGNORE INTO benchmark_points (id, journal_id, series_id, import_batch_id, source_type, source_key, event_utc, value, source_time_text, row_number) VALUES ($id, $journal, $series, NULL, $source, $key, $event, $value, $sourceTime, $row)";
                insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                insert.Parameters.AddWithValue("$journal", journalId.ToString("D"));
                insert.Parameters.AddWithValue("$series", seriesId);
                insert.Parameters.AddWithValue("$source", provider);
                insert.Parameters.AddWithValue("$key", sourceKey);
                insert.Parameters.AddWithValue("$event", eventUtc);
                insert.Parameters.AddWithValue("$value", NumberFormat.Decimal(point.Value));
                insert.Parameters.AddWithValue("$sourceTime", string.IsNullOrWhiteSpace(point.SourceTimeText) ? eventUtc : point.SourceTimeText);
                insert.Parameters.AddWithValue("$row", rowNumber);
                insert.ExecuteNonQuery();
            }

            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE benchmark_points SET import_batch_id = NULL, source_type = $source, source_key = $key, value = $value, source_time_text = $sourceTime, row_number = $row WHERE series_id = $series AND event_utc = $event";
                update.Parameters.AddWithValue("$source", provider);
                update.Parameters.AddWithValue("$key", sourceKey);
                update.Parameters.AddWithValue("$value", NumberFormat.Decimal(point.Value));
                update.Parameters.AddWithValue("$sourceTime", string.IsNullOrWhiteSpace(point.SourceTimeText) ? eventUtc : point.SourceTimeText);
                update.Parameters.AddWithValue("$row", rowNumber);
                update.Parameters.AddWithValue("$series", seriesId);
                update.Parameters.AddWithValue("$event", eventUtc);
                if (update.ExecuteNonQuery() > 0) stored++;
            }
        }

        using (var metadata = connection.CreateCommand())
        {
            metadata.Transaction = transaction;
            metadata.CommandText = "UPDATE benchmark_series SET provider = $provider, source_url = $sourceUrl, last_fetched_utc = $fetched, last_attempted_utc = $fetched, requested_start = $start, requested_end = $end, last_error = '' WHERE id = $id";
            metadata.Parameters.AddWithValue("$provider", provider);
            metadata.Parameters.AddWithValue("$sourceUrl", sourceUrl);
            metadata.Parameters.AddWithValue("$fetched", fetchedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            metadata.Parameters.AddWithValue("$start", requestedStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            metadata.Parameters.AddWithValue("$end", requestedEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            metadata.Parameters.AddWithValue("$id", seriesId);
            metadata.ExecuteNonQuery();
        }
        transaction.Commit();
        return stored;
    }

    public void RecordBenchmarkDownloadFailure(Guid journalId, string symbol, string provider, string sourceUrl, DateOnly requestedStart, DateOnly requestedEnd, DateTimeOffset attemptedUtc, string error)
    {
        _ = GetJournal(journalId) ?? throw new InvalidOperationException("Journal was not found.");
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        var seriesId = EnsureDownloadedBenchmarkSeries(connection, transaction, journalId, symbol, provider, sourceUrl);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE benchmark_series SET provider = $provider, source_url = $sourceUrl, last_attempted_utc = $attempted, requested_start = $start, requested_end = $end, last_error = $error WHERE id = $id";
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$sourceUrl", sourceUrl);
        command.Parameters.AddWithValue("$attempted", attemptedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$start", requestedStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$end", requestedEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$error", error.Length > 500 ? error[..500] : error);
        command.Parameters.AddWithValue("$id", seriesId);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public PagedResult<ImportBatch> GetImports(ImportQuery query)
    {
        _ = GetJournal(query.JournalId) ?? throw new InvalidOperationException("Journal was not found.");
        var pageSize = Math.Clamp(query.PageSize, 10, 100);
        var page = Math.Max(query.Page, 1);
        var filters = new List<string> { "journal_id = $journal" };
        using var connection = OpenConnection();
        using var count = connection.CreateCommand();
        count.Parameters.AddWithValue("$journal", query.JournalId.ToString("D"));
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            filters.Add("(file_name LIKE $search OR source_application LIKE $search OR source_type LIKE $search OR status LIKE $search)");
            count.Parameters.AddWithValue("$search", $"%{query.Search.Trim()}%");
        }
        count.CommandText = $"SELECT COUNT(*) FROM import_batches WHERE {string.Join(" AND ", filters)}";
        var totalCount = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        var imports = new List<ImportBatch>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT {ImportColumns} FROM import_batches WHERE {string.Join(" AND ", filters)} ORDER BY imported_utc DESC LIMIT $limit OFFSET $offset";
            command.Parameters.AddWithValue("$journal", query.JournalId.ToString("D"));
            if (!string.IsNullOrWhiteSpace(query.Search)) command.Parameters.AddWithValue("$search", $"%{query.Search.Trim()}%");
            command.Parameters.AddWithValue("$limit", pageSize);
            command.Parameters.AddWithValue("$offset", (page - 1) * pageSize);
            using var reader = command.ExecuteReader();
            while (reader.Read()) imports.Add(ReadImport(reader));
        }
        return new PagedResult<ImportBatch> { Items = imports, Page = page, PageSize = pageSize, TotalCount = totalCount };
    }

    public bool HasImportBatch(Guid journalId, Guid batchId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM import_batches WHERE id = $batch AND journal_id = $journal)";
        command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    public Trade? GetTrade(Guid tradeId) => GetTradeInternal(tradeId, null);

    public Trade? GetTrade(Guid journalId, Guid tradeId) => GetTradeInternal(tradeId, journalId);

    public Trade? GetTradeByReviewKey(Guid journalId, string reviewKey)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {TradeColumns} FROM {TradeFrom} WHERE t.journal_id = $journal AND t.review_key = $reviewKey LIMIT 1";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$reviewKey", reviewKey);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTrade(reader) : null;
    }

    public IReadOnlyList<TradeFillEvidence> GetTradeFillEvidence(Guid journalId, Guid tradeId, int limit = 101)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT f.event_utc, f.side, COALESCE(a.quantity, f.quantity), f.price, f.fees, f.source_type FROM trades t JOIN fills f ON f.journal_id = t.journal_id LEFT JOIN trade_fill_allocations a ON a.trade_id = t.id AND a.fill_id = f.id WHERE t.id = $trade AND t.journal_id = $journal AND (a.fill_id IS NOT NULL OR (f.import_batch_id = t.import_batch_id AND f.source_key = substr(t.source_key, 1, length(t.source_key) - length(CAST(t.sequence AS TEXT)) - 1))) ORDER BY f.event_utc, f.row_number, f.id LIMIT $limit";
        command.Parameters.AddWithValue("$trade", tradeId.ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 501));
        var fills = new List<TradeFillEvidence>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            fills.Add(new TradeFillEvidence(ParseDate(reader.GetString(0)), reader.GetString(1), reader.GetInt32(2), ParseDecimal(reader.GetString(3)), ParseDecimal(reader.GetString(4)), reader.GetString(5)));
        return fills;
    }

    public int GetImportWarningBatchCount(Guid journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM import_batches WHERE journal_id = $journal AND TRIM(message) <> '' AND TRIM(message) NOT GLOB 'Source timezone: *.'";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private Trade? GetTradeInternal(Guid tradeId, Guid? journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {TradeColumns} FROM {TradeFrom} WHERE t.id = $id" + (journalId.HasValue ? " AND t.journal_id = $journal" : string.Empty);
        command.Parameters.AddWithValue("$id", tradeId.ToString("D"));
        if (journalId.HasValue) command.Parameters.AddWithValue("$journal", journalId.Value.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTrade(reader) : null;
    }

    public IReadOnlyList<PersistedMarketDayFeature> GetMarketDayFeatureRows(string symbol, string sourceInterval, string featureVersion, DateOnly? startDate = null, DateOnly? endDate = null)
    {
        var normalizedSymbol = InstrumentCatalog.ExtractRoot(symbol);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var predicates = new List<string>
        {
            "symbol = $symbol",
            "source_interval = $interval",
            "feature_version = $version"
        };
        command.Parameters.AddWithValue("$symbol", normalizedSymbol);
        command.Parameters.AddWithValue("$interval", sourceInterval);
        command.Parameters.AddWithValue("$version", featureVersion);
        if (startDate.HasValue)
        {
            predicates.Add("trade_date >= $start");
            command.Parameters.AddWithValue("$start", startDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        if (endDate.HasValue)
        {
            predicates.Add("trade_date <= $end");
            command.Parameters.AddWithValue("$end", endDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        command.CommandText = $"SELECT {MarketFeatureColumns} FROM market_day_features WHERE {string.Join(" AND ", predicates)} ORDER BY trade_date";
        using var reader = command.ExecuteReader();
        var rows = new List<PersistedMarketDayFeature>();
        while (reader.Read()) rows.Add(ReadMarketDayFeature(reader));
        return rows;
    }

    public void ReplaceMarketDayFeatureRows(string symbol, string sourceInterval, string featureVersion, DateOnly startDate, DateOnly endDate, IEnumerable<PersistedMarketDayFeature> rows)
    {
        if (startDate > endDate) throw new ArgumentException("The feature replacement start date must not be later than its end date.");
        var normalizedSymbol = InstrumentCatalog.ExtractRoot(symbol);
        var selected = rows
            .Where(row => row.TradeDate >= startDate && row.TradeDate <= endDate)
            .ToArray();
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM market_day_features WHERE feature_version = $version AND source_interval = $interval AND symbol = $symbol AND trade_date >= $start AND trade_date <= $end";
            delete.Parameters.AddWithValue("$version", featureVersion);
            delete.Parameters.AddWithValue("$interval", sourceInterval);
            delete.Parameters.AddWithValue("$symbol", normalizedSymbol);
            delete.Parameters.AddWithValue("$start", startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            delete.Parameters.AddWithValue("$end", endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            delete.ExecuteNonQuery();
        }

        const string insertSql = "INSERT INTO market_day_features (feature_version, source_interval, symbol, trade_date, open, high, low, close, rth_range_points, atr20, normalized_range, open_to_close_points, directional_efficiency, path_efficiency, close_location, vwap_crossings, percent_session_above_vwap, percent_session_below_vwap, percent_higher_highs, percent_higher_lows, percent_lower_highs, percent_lower_lows, maximum_favorable_directional_excursion, maximum_countertrend_excursion, overnight_high, overnight_low, overnight_range, overnight_direction, gap_from_prior_rth_close, gap_direction, volatility_measure_points, direction, rth_bar_count, overnight_bar_count, updated_utc) VALUES ($version, $interval, $symbol, $date, $open, $high, $low, $close, $range, $atr, $normalized, $openClose, $efficiency, $path, $location, $crossings, $above, $below, $higherHighs, $higherLows, $lowerHighs, $lowerLows, $favorable, $countertrend, $overnightHigh, $overnightLow, $overnightRange, $overnightDirection, $gap, $gapDirection, $volatility, $direction, $rthBars, $overnightBars, $updated) ON CONFLICT(feature_version, source_interval, symbol, trade_date) DO UPDATE SET open = excluded.open, high = excluded.high, low = excluded.low, close = excluded.close, rth_range_points = excluded.rth_range_points, atr20 = excluded.atr20, normalized_range = excluded.normalized_range, open_to_close_points = excluded.open_to_close_points, directional_efficiency = excluded.directional_efficiency, path_efficiency = excluded.path_efficiency, close_location = excluded.close_location, vwap_crossings = excluded.vwap_crossings, percent_session_above_vwap = excluded.percent_session_above_vwap, percent_session_below_vwap = excluded.percent_session_below_vwap, percent_higher_highs = excluded.percent_higher_highs, percent_higher_lows = excluded.percent_higher_lows, percent_lower_highs = excluded.percent_lower_highs, percent_lower_lows = excluded.percent_lower_lows, maximum_favorable_directional_excursion = excluded.maximum_favorable_directional_excursion, maximum_countertrend_excursion = excluded.maximum_countertrend_excursion, overnight_high = excluded.overnight_high, overnight_low = excluded.overnight_low, overnight_range = excluded.overnight_range, overnight_direction = excluded.overnight_direction, gap_from_prior_rth_close = excluded.gap_from_prior_rth_close, gap_direction = excluded.gap_direction, volatility_measure_points = excluded.volatility_measure_points, direction = excluded.direction, rth_bar_count = excluded.rth_bar_count, overnight_bar_count = excluded.overnight_bar_count, updated_utc = excluded.updated_utc";
        foreach (var row in selected)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = insertSql;
            insert.Parameters.AddWithValue("$version", featureVersion);
            insert.Parameters.AddWithValue("$interval", sourceInterval);
            insert.Parameters.AddWithValue("$symbol", normalizedSymbol);
            insert.Parameters.AddWithValue("$date", row.TradeDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$open", NumberFormat.Decimal(row.Open));
            insert.Parameters.AddWithValue("$high", NumberFormat.Decimal(row.High));
            insert.Parameters.AddWithValue("$low", NumberFormat.Decimal(row.Low));
            insert.Parameters.AddWithValue("$close", NumberFormat.Decimal(row.Close));
            insert.Parameters.AddWithValue("$range", NumberFormat.Decimal(row.RthRangePoints));
            AddNullable(insert, "$atr", row.Atr20);
            AddNullable(insert, "$normalized", row.NormalizedRange);
            insert.Parameters.AddWithValue("$openClose", NumberFormat.Decimal(row.OpenToClosePoints));
            insert.Parameters.AddWithValue("$efficiency", NumberFormat.Decimal(row.DirectionalEfficiency));
            insert.Parameters.AddWithValue("$path", NumberFormat.Decimal(row.PathEfficiency));
            AddNullable(insert, "$location", row.CloseLocation);
            insert.Parameters.AddWithValue("$crossings", row.VwapCrossings);
            AddNullable(insert, "$above", row.PercentSessionAboveVwap);
            AddNullable(insert, "$below", row.PercentSessionBelowVwap);
            AddNullable(insert, "$higherHighs", row.PercentHigherHighs);
            AddNullable(insert, "$higherLows", row.PercentHigherLows);
            AddNullable(insert, "$lowerHighs", row.PercentLowerHighs);
            AddNullable(insert, "$lowerLows", row.PercentLowerLows);
            AddNullable(insert, "$favorable", row.MaximumFavorableDirectionalExcursion);
            AddNullable(insert, "$countertrend", row.MaximumCountertrendExcursion);
            AddNullable(insert, "$overnightHigh", row.OvernightHigh);
            AddNullable(insert, "$overnightLow", row.OvernightLow);
            AddNullable(insert, "$overnightRange", row.OvernightRange);
            insert.Parameters.AddWithValue("$overnightDirection", row.OvernightDirection);
            AddNullable(insert, "$gap", row.GapFromPriorRthClose);
            insert.Parameters.AddWithValue("$gapDirection", row.GapDirection);
            AddNullable(insert, "$volatility", row.VolatilityMeasurePoints);
            insert.Parameters.AddWithValue("$direction", row.Direction);
            insert.Parameters.AddWithValue("$rthBars", row.RthBarCount);
            insert.Parameters.AddWithValue("$overnightBars", row.OvernightBarCount);
            insert.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IReadOnlyList<MarketFeatureDirtyRange> GetMarketFeatureDirtyRanges(string? symbol = null)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT symbol, start_date, end_date FROM market_feature_dirty_ranges" + (string.IsNullOrWhiteSpace(symbol) ? string.Empty : " WHERE symbol = $symbol") + " ORDER BY symbol, start_date";
        if (!string.IsNullOrWhiteSpace(symbol)) command.Parameters.AddWithValue("$symbol", InstrumentCatalog.ExtractRoot(symbol));
        using var reader = command.ExecuteReader();
        var ranges = new List<MarketFeatureDirtyRange>();
        while (reader.Read())
        {
            if (DateOnly.TryParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) &&
                DateOnly.TryParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
                ranges.Add(new MarketFeatureDirtyRange { Symbol = reader.GetString(0), StartDate = start, EndDate = end });
        }
        return ranges;
    }

    public void MarkMarketFeatureDirty(IEnumerable<MarketFeatureDirtyRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        var normalized = ranges
            .Where(range => !string.IsNullOrWhiteSpace(range.Symbol) && range.StartDate <= range.EndDate)
            .GroupBy(range => InstrumentCatalog.ExtractRoot(range.Symbol), StringComparer.OrdinalIgnoreCase)
            .Select(group => new MarketFeatureDirtyRange
            {
                Symbol = group.Key,
                StartDate = group.Min(range => range.StartDate),
                EndDate = group.Max(range => range.EndDate)
            })
            .ToArray();
        if (normalized.Length == 0) return;
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        foreach (var range in normalized)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO market_feature_dirty_ranges (id, symbol, start_date, end_date, created_utc) VALUES ($id, $symbol, $start, $end, $created) ON CONFLICT(symbol, start_date, end_date) DO NOTHING";
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$symbol", range.Symbol);
            command.Parameters.AddWithValue("$start", range.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$end", range.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void ClearMarketFeatureDirtyRanges(string symbol, DateOnly startDate, DateOnly endDate)
    {
        if (startDate > endDate) return;
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        // Import invalidation is widened by a day on either side because the
        // source timestamp is UTC while session assignment is local-time.
        // Allow that small boundary padding to be cleared after a successful
        // rebuild without dropping a genuinely later dirty range.
        command.CommandText = "DELETE FROM market_feature_dirty_ranges WHERE symbol = $symbol AND start_date <= $end AND end_date >= $start AND end_date <= $clearEnd";
        command.Parameters.AddWithValue("$symbol", InstrumentCatalog.ExtractRoot(symbol));
        command.Parameters.AddWithValue("$start", startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$end", endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$clearEnd", endDate.AddDays(2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<Bar> GetBarsForTrade(Guid journalId, string symbol, DateTimeOffset start, DateTimeOffset end, string interval = "source")
    {
        var normalizedSymbol = InstrumentCatalog.ExtractRoot(symbol);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        // Market bars are shared across journals. The journal argument remains
        // for API compatibility with the journal-scoped trade pages.
        command.CommandText = "SELECT b.id, b.series_id, s.symbol, s.interval, b.event_utc, b.open, b.high, b.low, b.close, b.volume, b.number_of_trades, b.bid_volume, b.ask_volume FROM bars b JOIN bar_series s ON s.id = b.series_id WHERE s.symbol = $symbol AND ($interval = '' OR s.interval = $interval) AND b.event_utc >= $start AND b.event_utc <= $end ORDER BY b.event_utc, b.id";
        command.Parameters.AddWithValue("$symbol", normalizedSymbol);
        command.Parameters.AddWithValue("$interval", interval);
        command.Parameters.AddWithValue("$start", start.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$end", end.ToString("O", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        var bars = new List<Bar>();
        while (reader.Read()) bars.Add(ReadBar(reader));
        return bars.GroupBy(x => x.EventUtc).Select(x => x.First()).ToArray();
    }

    public bool HasBarSeries(Guid journalId, string symbol)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM bar_series WHERE symbol = $symbol)";
        command.Parameters.AddWithValue("$symbol", InstrumentCatalog.ExtractRoot(symbol));
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    public IReadOnlyList<BarSeriesAvailability> GetBarSeriesAvailability(Guid journalId, string symbol)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        // Probe the ends of each time index instead of aggregating its entire history.
        // Legacy databases can contain multiple physical series for an interval.
        command.CommandText = "SELECT s.id, s.symbol, s.interval, (SELECT event_utc FROM bars WHERE series_id = s.id ORDER BY event_utc LIMIT 1), (SELECT event_utc FROM bars WHERE series_id = s.id ORDER BY event_utc DESC LIMIT 1) FROM bar_series s WHERE s.symbol = $symbol ORDER BY CASE WHEN s.interval = 'source' THEN 1 ELSE 0 END, s.interval, s.id";
        command.Parameters.AddWithValue("$symbol", InstrumentCatalog.ExtractRoot(symbol));
        using var reader = command.ExecuteReader();
        var sources = new List<(string Id, string Symbol, string Interval, DateTimeOffset? First, DateTimeOffset? Last)>();
        while (reader.Read())
            sources.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : ParseDate(reader.GetString(3)),
                reader.IsDBNull(4) ? null : ParseDate(reader.GetString(4))));

        return sources.GroupBy(source => (source.Symbol, source.Interval)).Select(group => new BarSeriesAvailability
        {
            Symbol = group.Key.Symbol,
            Interval = group.Key.Interval,
            IntervalMinutes = BarIntervals.TryGetMinutes(group.Key.Interval, out var minutes) ? minutes : 0,
            FirstEventUtc = group.Min(source => source.First),
            LastEventUtc = group.Max(source => source.Last),
            SourceSeriesIds = group.Select(source => source.Id).ToArray()
        }).ToArray();
    }

    public IReadOnlyList<BarSeriesInfo> GetBarSeries(Guid journalId, string symbol)
    {
        var normalizedSymbol = InstrumentCatalog.ExtractRoot(symbol);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT s.symbol, s.interval, COUNT(DISTINCT b.event_utc), MIN(b.event_utc), MAX(b.event_utc) FROM bar_series s LEFT JOIN bars b ON b.series_id = s.id WHERE s.symbol = $symbol GROUP BY s.symbol, s.interval ORDER BY CASE WHEN s.interval = 'source' THEN 1 ELSE 0 END, s.interval";
        command.Parameters.AddWithValue("$symbol", normalizedSymbol);
        using var reader = command.ExecuteReader();
        var series = new List<BarSeriesInfo>();
        while (reader.Read())
        {
            var interval = reader.GetString(1);
            series.Add(new BarSeriesInfo
            {
                Symbol = reader.GetString(0),
                Interval = interval,
                IntervalMinutes = BarIntervals.TryGetMinutes(interval, out var minutes) ? minutes : 0,
                BarCount = reader.GetInt64(2),
                FirstEventUtc = reader.IsDBNull(3) ? null : ParseDate(reader.GetString(3)),
                LastEventUtc = reader.IsDBNull(4) ? null : ParseDate(reader.GetString(4))
            });
        }
        return series;
    }

    public IReadOnlyList<string> GetOhlcSymbols()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT symbol FROM bar_series WHERE length(trim(symbol)) > 0 ORDER BY symbol COLLATE NOCASE";
        using var reader = command.ExecuteReader();
        var symbols = new List<string>();
        while (reader.Read()) symbols.Add(reader.GetString(0));
        return symbols;
    }

    public OhlcCalendar GetOhlcCalendar(DateOnly startMonth, string symbol = "")
    {
        var firstMonth = new DateOnly(startMonth.Year, startMonth.Month, 1);
        var rangeStart = new DateTimeOffset(firstMonth.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var rangeEnd = new DateTimeOffset(firstMonth.AddMonths(3).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var normalizedSymbol = string.IsNullOrWhiteSpace(symbol) ? string.Empty : InstrumentCatalog.ExtractRoot(symbol);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT s.symbol, s.interval, substr(b.event_utc, 1, 10), COUNT(*) FROM bars b JOIN bar_series s ON s.id = b.series_id WHERE ($symbol = '' OR s.symbol = $symbol) AND b.event_utc >= $start AND b.event_utc < $end GROUP BY s.symbol, s.interval, substr(b.event_utc, 1, 10) ORDER BY s.symbol COLLATE NOCASE, s.interval, substr(b.event_utc, 1, 10)";
        command.Parameters.AddWithValue("$symbol", normalizedSymbol);
        command.Parameters.AddWithValue("$start", rangeStart.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$end", rangeEnd.ToString("O", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        var rows = new List<(string SeriesKey, DateOnly Date, long BarCount, int IntervalMinutes)>();
        while (reader.Read())
        {
            if (!DateOnly.TryParseExact(reader.GetString(2), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                continue;

            var seriesSymbol = reader.GetString(0);
            var interval = reader.GetString(1);
            rows.Add(($"{seriesSymbol}\u001f{interval}", date, reader.GetInt64(3), BarIntervals.TryGetMinutes(interval, out var minutes) ? minutes : 0));
        }

        var coverageByDate = rows
            .GroupBy(x => x.Date)
            .ToDictionary(
                group => group.Key,
                group => new OhlcCalendarCell
                {
                    Date = group.Key,
                    Coverage = group.Any(x => IsFullCalendarDay(x.BarCount, x.IntervalMinutes)) ? "full" : "partial",
                    BarCount = checked(group.Sum(x => x.BarCount)),
                    SeriesCount = group.Select(x => x.SeriesKey).Distinct(StringComparer.Ordinal).Count()
                });

        var months = Enumerable.Range(0, 3)
            .Select(offset => BuildCalendarMonth(firstMonth.AddMonths(offset), coverageByDate))
            .ToArray();
        return new OhlcCalendar { StartMonth = firstMonth, Months = months };
    }

    public OhlcClearResult ClearOhlcData()
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        long Count(string sql, params (string Name, string Value)[] parameters)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var parameter in parameters)
                command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
        }

        var result = new OhlcClearResult
        {
            BarCount = Count("SELECT COUNT(*) FROM bars"),
            SeriesCount = Count("SELECT COUNT(*) FROM bar_series"),
            ImportBatchCount = Count(
                "SELECT COUNT(*) FROM import_batches WHERE source_type IN ($sierra, $legacy)",
                ("$sierra", TradeFoundryConstants.SierraOhlcBars),
                ("$legacy", TradeFoundryConstants.OhlcvBars))
        };

        foreach (var sql in new[]
        {
            "DELETE FROM journal_bar_series",
            "DELETE FROM bar_imports",
            "DELETE FROM bars",
            "DELETE FROM bar_series"
        })
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        using (var raw = connection.CreateCommand())
        {
            raw.Transaction = transaction;
            raw.CommandText = "DELETE FROM raw_records WHERE import_batch_id IN (SELECT id FROM import_batches WHERE source_type IN ($sierra, $legacy))";
            raw.Parameters.AddWithValue("$sierra", TradeFoundryConstants.SierraOhlcBars);
            raw.Parameters.AddWithValue("$legacy", TradeFoundryConstants.OhlcvBars);
            raw.ExecuteNonQuery();
        }

        using (var batches = connection.CreateCommand())
        {
            batches.Transaction = transaction;
            batches.CommandText = "DELETE FROM import_batches WHERE source_type IN ($sierra, $legacy)";
            batches.Parameters.AddWithValue("$sierra", TradeFoundryConstants.SierraOhlcBars);
            batches.Parameters.AddWithValue("$legacy", TradeFoundryConstants.OhlcvBars);
            batches.ExecuteNonQuery();
        }

        transaction.Commit();
        return result;
    }

    public BarQueryResult GetBarWindow(Guid journalId, string symbol, DateTimeOffset start, DateTimeOffset end, string requestedInterval = BarIntervals.Source)
        => GetBarWindow(journalId, symbol, start, end, requestedInterval, GetBarSeriesAvailability(journalId, symbol));

    internal BarQueryResult GetBarWindow(Guid journalId, string symbol, DateTimeOffset start, DateTimeOffset end, string requestedInterval, IReadOnlyList<BarSeriesAvailability> available)
    {
        var requested = BarIntervals.Normalize(requestedInterval);
        var fullyCovered = available.Where(x => x.FirstEventUtc.HasValue && x.LastEventUtc.HasValue && x.FirstEventUtc.Value <= start && x.LastEventUtc.Value >= end).ToArray();
        var overlapping = available.Where(x => x.FirstEventUtc.HasValue && x.LastEventUtc.HasValue && x.FirstEventUtc.Value <= end && x.LastEventUtc.Value >= start).ToArray();
        var candidates = fullyCovered.Length > 0 ? fullyCovered : overlapping.Length > 0 ? overlapping : available.ToArray();
        var requestedMinutes = BarIntervals.TryGetMinutes(requested, out var targetMinutes) ? targetMinutes : 0;
        var selected = SelectBarSeries(candidates, requestedMinutes);
        if (selected is null)
        {
            return new BarQueryResult
            {
                AvailableSeries = available,
                RequestedInterval = requested,
                AvailabilityNote = "No bar data is available for this symbol."
            };
        }

        var sourceBars = GetBarsForTrade(journalId, symbol, start, end, selected.Interval);
        var sourceMinutes = selected.IntervalMinutes;
        var consolidated = requestedMinutes > 0 && sourceMinutes > 0 && sourceMinutes < requestedMinutes;
        var coarser = requestedMinutes > 0 && sourceMinutes > requestedMinutes;
        var bars = consolidated ? ConsolidateBars(sourceBars, requestedMinutes) : sourceBars;
        var note = string.Empty;
        if (coarser)
        {
            note = $"Only {selected.Label} data was available for this trade window; the requested {BarIntervals.Label(requested)} timeframe was not available.";
        }
        else if (consolidated)
        {
            note = $"Displaying {BarIntervals.Label(requested)} bars consolidated from {selected.Label} data.";
        }

        return new BarQueryResult
        {
            Bars = bars,
            AvailableSeries = available,
            RequestedInterval = requested,
            ResolvedInterval = consolidated ? requested : selected.Interval,
            IsConsolidated = consolidated,
            IsCoarserThanRequested = coarser,
            AvailabilityNote = note
        };
    }

    public BarHistoryPage GetBarHistoryPage(Guid journalId, string symbol, string requestedInterval, DateTimeOffset cursor, bool before, int limit = 300)
    {
        if (limit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit), "The bar page size must be between 1 and 500.");

        var requested = BarIntervals.Normalize(requestedInterval, allowSource: true);
        var available = GetBarSeriesAvailability(journalId, symbol);
        var requestedMinutes = BarIntervals.TryGetMinutes(requested, out var targetMinutes) ? targetMinutes : 0;
        var selected = SelectBarSeries(available, requestedMinutes);
        if (selected is null)
        {
            return new BarHistoryPage
            {
                ResolvedInterval = requested,
                HasMore = false
            };
        }

        var sourceMinutes = selected.IntervalMinutes;
        var consolidated = requestedMinutes > 0 && sourceMinutes > 0 && sourceMinutes < requestedMinutes;
        var sourceLimit = consolidated
            ? checked((limit + 2) * Math.Max(1, requestedMinutes / sourceMinutes) + 2)
            : limit + 1;
        var queryCursor = cursor;
        if (consolidated)
        {
            var bucketTicks = TimeSpan.TicksPerMinute * (long)requestedMinutes;
            var bucketStartTicks = cursor.ToUniversalTime().UtcDateTime.Ticks / bucketTicks * bucketTicks;
            queryCursor = new DateTimeOffset(new DateTime(bucketStartTicks, DateTimeKind.Utc));
            if (!before)
                queryCursor = queryCursor.AddMinutes(requestedMinutes);
        }
        var sourceBars = GetBarHistoryRaw(selected, queryCursor, before, sourceLimit, afterInclusive: consolidated && !before);
        var candidates = consolidated ? ConsolidateBars(sourceBars, requestedMinutes) : sourceBars;
        var ordered = candidates.OrderBy(x => x.EventUtc).ToArray();
        var hasMore = ordered.Length > limit || sourceBars.Count >= sourceLimit;
        var page = before
            ? ordered.Skip(Math.Max(0, ordered.Length - limit)).Take(limit).ToArray()
            : ordered.Take(limit).ToArray();

        return new BarHistoryPage
        {
            Bars = page,
            ResolvedInterval = consolidated ? requested : selected.Interval,
            HasMore = hasMore
        };
    }

    private IReadOnlyList<Bar> GetBarHistoryRaw(BarSeriesAvailability series, DateTimeOffset cursor, bool before, int limit, bool afterInclusive)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var comparison = before ? "<" : afterInclusive ? ">=" : ">";
        var order = before ? "DESC" : "ASC";
        // event_utc is unique within a physical series. Fixing series_id lets
        // SQLite walk its time index and stop at LIMIT without sorting history.
        command.CommandText = $"SELECT b.id, b.series_id, $symbol, $interval, b.event_utc, b.open, b.high, b.low, b.close, b.volume, b.number_of_trades, b.bid_volume, b.ask_volume FROM bars b WHERE b.series_id = $series AND b.event_utc {comparison} $cursor ORDER BY b.event_utc {order} LIMIT $limit";
        var seriesParameter = command.Parameters.AddWithValue("$series", string.Empty);
        command.Parameters.AddWithValue("$symbol", series.Symbol);
        command.Parameters.AddWithValue("$interval", series.Interval);
        command.Parameters.AddWithValue("$cursor", cursor.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$limit", limit);

        var bars = new List<Bar>();
        foreach (var sourceId in series.SourceSeriesIds)
        {
            seriesParameter.Value = sourceId;
            using var reader = command.ExecuteReader();
            while (reader.Read()) bars.Add(ReadBar(reader));
        }
        var merged = bars.OrderBy(bar => bar.EventUtc).ThenBy(bar => bar.Id)
            .GroupBy(bar => bar.EventUtc).Select(group => group.First()).ToArray();
        return before ? merged.TakeLast(limit).ToArray() : merged.Take(limit).ToArray();
    }

    private static BarSeriesAvailability? SelectBarSeries(IReadOnlyList<BarSeriesAvailability> available, int requestedMinutes)
    {
        if (available.Count == 0) return null;
        if (requestedMinutes == 0)
            return available.Where(x => x.IntervalMinutes > 0).OrderBy(x => x.IntervalMinutes).FirstOrDefault()
                ?? available.FirstOrDefault(x => x.Interval.Equals(BarIntervals.Source, StringComparison.OrdinalIgnoreCase));

        return available.FirstOrDefault(x => x.IntervalMinutes == requestedMinutes)
            ?? available.Where(x => x.IntervalMinutes > 0 && x.IntervalMinutes < requestedMinutes && requestedMinutes % x.IntervalMinutes == 0)
                .OrderByDescending(x => x.IntervalMinutes)
                .FirstOrDefault()
            ?? available.Where(x => x.IntervalMinutes > requestedMinutes).OrderBy(x => x.IntervalMinutes).FirstOrDefault()
            ?? available.Where(x => x.IntervalMinutes > 0).OrderBy(x => Math.Abs(x.IntervalMinutes - requestedMinutes)).FirstOrDefault()
            ?? available.FirstOrDefault(x => x.Interval.Equals(BarIntervals.Source, StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<Bar> ConsolidateBars(IReadOnlyList<Bar> source, int targetMinutes)
    {
        if (source.Count == 0) return Array.Empty<Bar>();
        var ticksPerBucket = TimeSpan.TicksPerMinute * (long)targetMinutes;
        return source
            .OrderBy(x => x.EventUtc)
            .GroupBy(x => x.EventUtc.UtcDateTime.Ticks / ticksPerBucket)
            .Select(group =>
            {
                var items = group.OrderBy(x => x.EventUtc).ToArray();
                var first = items[0];
                var last = items[^1];
                return new Bar
                {
                    SeriesId = first.SeriesId,
                    Symbol = first.Symbol,
                    Interval = BarIntervals.Format(targetMinutes),
                    EventUtc = new DateTimeOffset(new DateTime(group.Key * ticksPerBucket, DateTimeKind.Utc)),
                    Open = first.Open,
                    High = items.Max(x => x.High),
                    Low = items.Min(x => x.Low),
                    Close = last.Close,
                    Volume = SumBars(items.Select(x => x.Volume)),
                    NumberOfTrades = SumBars(items.Select(x => x.NumberOfTrades)),
                    BidVolume = SumBars(items.Select(x => x.BidVolume)),
                    AskVolume = SumBars(items.Select(x => x.AskVolume))
                };
            })
            .ToArray();
    }

    private static OhlcCalendarMonth BuildCalendarMonth(DateOnly month, IReadOnlyDictionary<DateOnly, OhlcCalendarCell> coverageByDate)
    {
        var cells = new List<OhlcCalendarCell>();
        for (var leading = 0; leading < (int)month.DayOfWeek; leading++)
            cells.Add(new OhlcCalendarCell());

        for (var day = 1; day <= DateTime.DaysInMonth(month.Year, month.Month); day++)
        {
            var date = new DateOnly(month.Year, month.Month, day);
            cells.Add(coverageByDate.TryGetValue(date, out var coverage)
                ? coverage
                : new OhlcCalendarCell { Date = date });
        }

        while (cells.Count % 7 != 0)
            cells.Add(new OhlcCalendarCell());

        return new OhlcCalendarMonth { Month = month, Cells = cells };
    }

    private static bool IsFullCalendarDay(long barCount, int intervalMinutes)
    {
        if (intervalMinutes <= 0) return barCount > 0;
        var minutes = intervalMinutes;
        var minimumExpected = Math.Max(1L, (390L + minutes - 1) / minutes);
        var threshold = Math.Max(1L, (long)Math.Ceiling(minimumExpected * 0.9d));
        return barCount >= threshold;
    }

    private static long? SumBars(IEnumerable<long?> values)
    {
        var present = values.Where(x => x.HasValue).Select(x => x!.Value).ToArray();
        return present.Length == 0 ? null : checked(present.Sum());
    }

    private static void AddMarketFeatureDirtyRange(IDictionary<string, (DateOnly Start, DateOnly End)> ranges, BarDraft bar)
    {
        var symbol = InstrumentCatalog.ExtractRoot(bar.Symbol);
        if (string.IsNullOrWhiteSpace(symbol)) return;
        var utcDate = DateOnly.FromDateTime(bar.EventUtc.UtcDateTime.Date);
        var range = (utcDate.AddDays(-1), utcDate.AddDays(1));
        if (ranges.TryGetValue(symbol, out var existing))
            ranges[symbol] = (existing.Start < range.Item1 ? existing.Start : range.Item1, existing.End > range.Item2 ? existing.End : range.Item2);
        else
            ranges[symbol] = range;
    }

    private static IReadOnlyList<MarketFeatureDirtyRange> ToMarketFeatureDirtyRanges(IReadOnlyDictionary<string, (DateOnly Start, DateOnly End)> ranges) =>
        ranges.Select(item => new MarketFeatureDirtyRange { Symbol = item.Key, StartDate = item.Value.Start, EndDate = item.Value.End }).ToArray();

    public ImportResult CommitImport(Guid journalId, string fileName, ParsedImport parsed, string groupingPolicy, string interval, string? sourceTimeZone = null, WatchedImportRequest? watchedImport = null)
    {
        var batchId = Guid.NewGuid();
        var importedUtc = DateTimeOffset.UtcNow;
        var newRows = 0;
        var duplicateRows = 0;
        var insertedFills = 0;
        var insertedOrderEvents = 0;
        var dirtyBySymbol = new Dictionary<string, (DateOnly Start, DateOnly End)>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in parsed.Records)
            if (record.Bar is not null)
                AddMarketFeatureDirtyRange(dirtyBySymbol, record.Bar);
        var messages = new List<string>(parsed.Warnings);
        if (!string.IsNullOrWhiteSpace(sourceTimeZone))
            messages.Add($"Source timezone: {TimeZoneCatalog.CanonicalId(sourceTimeZone)}.");
        // Source-defined adapters (for example NinjaTrader Trades) keep the source's own
        // pairing; the journal's fill-grouping policy does not apply to them.
        var directTradeGrouping = string.IsNullOrWhiteSpace(parsed.GroupingPolicyOverride) ? groupingPolicy : parsed.GroupingPolicyOverride;
        if (parsed.Records.Any(record => record.Trade is not null))
            messages.Add($"Trades use {TradeFoundryConstants.SourceApplicationName(parsed.SourceApplication)}'s source-defined pairing, not flat-to-flat positions.");

        using (var connection = OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            using (var batch = connection.CreateCommand())
            {
                batch.Transaction = transaction;
                batch.CommandText = "INSERT INTO import_batches (id, journal_id, file_name, source_application, source_type, imported_utc, total_rows, new_rows, duplicate_rows, status, message) VALUES ($id, $journal, $file, $application, $source, $utc, $total, 0, 0, 'completed', '')";
                batch.Parameters.AddWithValue("$id", batchId.ToString("D"));
                batch.Parameters.AddWithValue("$journal", journalId.ToString("D"));
                batch.Parameters.AddWithValue("$file", fileName);
                batch.Parameters.AddWithValue("$application", parsed.SourceApplication);
                batch.Parameters.AddWithValue("$source", parsed.SourceType);
                batch.Parameters.AddWithValue("$utc", importedUtc.ToString("O", CultureInfo.InvariantCulture));
                batch.Parameters.AddWithValue("$total", parsed.Records.Count + parsed.Trades.Count);
                batch.ExecuteNonQuery();
            }

            foreach (var record in parsed.Records)
            {
                // Bar records keep no raw payload: the normalized bar row is the evidence, and
                // InsertBar deduplicates on the shared bar itself.
                var barOnly = record.Bar is not null && record.Fill is null && record.OrderEvent is null && record.AccountBalance is null && record.Benchmark is null && record.Trade is null;
                if (!barOnly)
                {
                    using var raw = connection.CreateCommand();
                    raw.Transaction = transaction;
                    raw.CommandText = "INSERT OR IGNORE INTO raw_records (id, journal_id, import_batch_id, source_type, source_key, row_number, payload_json, status) VALUES ($id, $journal, $batch, $source, $key, $row, $payload, 'new')";
                    raw.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                    raw.Parameters.AddWithValue("$journal", journalId.ToString("D"));
                    raw.Parameters.AddWithValue("$batch", batchId.ToString("D"));
                    raw.Parameters.AddWithValue("$source", record.SourceType);
                    raw.Parameters.AddWithValue("$key", record.SourceKey);
                    raw.Parameters.AddWithValue("$row", record.RowNumber);
                    raw.Parameters.AddWithValue("$payload", EncodeRawPayload(record.PayloadJson));
                    if (raw.ExecuteNonQuery() == 0)
                    {
                        duplicateRows++;
                        continue;
                    }

                    newRows++;
                    if (record.Fill is not null && InsertFill(connection, transaction, journalId, batchId, record.Fill)) insertedFills++;
                    if (record.OrderEvent is not null && InsertOrderEvent(connection, transaction, journalId, batchId, record.OrderEvent)) insertedOrderEvents++;
                    if (record.AccountBalance is not null) InsertAccountBalanceEvent(connection, transaction, journalId, batchId, record.AccountBalance);
                    if (record.Benchmark is not null) InsertBenchmarkPoint(connection, transaction, journalId, batchId, record.Benchmark);
                    // The typed trade shares the raw row's identity, so it is written only with a new
                    // raw row and the pair counts once.
                    if (record.Trade is not null) InsertDirectTrade(connection, transaction, journalId, batchId, record.Trade, directTradeGrouping);
                }

                if (record.Bar is not null)
                {
                    if (InsertBar(connection, transaction, journalId, batchId, record.Bar)) newRows++;
                    else duplicateRows++;
                }
            }

            foreach (var trade in parsed.Trades)
            {
                if (InsertDirectTrade(connection, transaction, journalId, batchId, trade, directTradeGrouping)) newRows++;
                else duplicateRows++;
            }

            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE import_batches SET new_rows = $new, duplicate_rows = $duplicates, message = $message WHERE id = $id";
            update.Parameters.AddWithValue("$new", newRows);
            update.Parameters.AddWithValue("$duplicates", duplicateRows);
            update.Parameters.AddWithValue("$message", string.Join(" ", messages));
            update.Parameters.AddWithValue("$id", batchId.ToString("D"));
            update.ExecuteNonQuery();

            if (watchedImport is not null)
            {
                using var watched = connection.CreateCommand();
                watched.Transaction = transaction;
                watched.CommandText = "INSERT INTO watched_import_files (journal_id, file_path, content_hash, status, message, updated_utc, import_batch_id) VALUES ($journal, $path, $hash, 'completed', '', $updated, $batch) ON CONFLICT(journal_id, file_path) DO UPDATE SET content_hash = excluded.content_hash, status = 'completed', message = '', updated_utc = excluded.updated_utc, import_batch_id = excluded.import_batch_id";
                watched.Parameters.AddWithValue("$journal", watchedImport.JournalId.ToString("D"));
                watched.Parameters.AddWithValue("$path", Path.GetFullPath(watchedImport.FilePath));
                watched.Parameters.AddWithValue("$hash", watchedImport.ContentHash);
                watched.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                watched.Parameters.AddWithValue("$batch", batchId.ToString("D"));
                watched.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        if (insertedOrderEvents > 0) OrderEventsChanged();
        if (insertedFills > 0 || insertedOrderEvents > 0)
            RebuildFlatTrades(journalId, groupingPolicy);
        MarkMarketFeatureDirty(ToMarketFeatureDirtyRanges(dirtyBySymbol));

        var batchResult = GetImport(batchId) ?? throw new InvalidOperationException("The import batch could not be read after commit.");
        return new ImportResult
        {
            Batch = batchResult,
            Warnings = parsed.Warnings,
            ResolvedBarInterval = parsed.ResolvedBarInterval,
            ResolvedTimeZone = TimeZoneCatalog.CanonicalId(sourceTimeZone)
        };
    }

    public ImportResult CommitStreamingBarImport(Guid journalId, string fileName, IEnumerable<ParsedRecord> records, string interval, string sourceTimeZone, Func<IReadOnlyList<string>> getWarnings, CancellationToken cancellationToken = default)
    {
        var batchId = Guid.NewGuid();
        var importedUtc = DateTimeOffset.UtcNow;
        var newRows = 0;
        var duplicateRows = 0;
        var totalRows = 0;
        var dirtyBySymbol = new Dictionary<string, (DateOnly Start, DateOnly End)>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> warnings = Array.Empty<string>();
        var sourceType = TradeFoundryConstants.SierraOhlcBars;
        var sourceApplication = TradeFoundryConstants.SierraChart;

        using (var connection = OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            using (var batch = connection.CreateCommand())
            {
                batch.Transaction = transaction;
                batch.CommandText = "INSERT INTO import_batches (id, journal_id, file_name, source_application, source_type, imported_utc, total_rows, new_rows, duplicate_rows, status, message) VALUES ($id, $journal, $file, $application, $source, $utc, 0, 0, 0, 'completed', '')";
                batch.Parameters.AddWithValue("$id", batchId.ToString("D"));
                batch.Parameters.AddWithValue("$journal", journalId.ToString("D"));
                batch.Parameters.AddWithValue("$file", fileName);
                batch.Parameters.AddWithValue("$application", sourceApplication);
                batch.Parameters.AddWithValue("$source", sourceType);
                batch.Parameters.AddWithValue("$utc", importedUtc.ToString("O", CultureInfo.InvariantCulture));
                batch.ExecuteNonQuery();
            }

            using var findSeries = connection.CreateCommand();
            findSeries.Transaction = transaction;
            findSeries.CommandText = "SELECT id FROM bar_series WHERE symbol = $symbol AND interval = $interval ORDER BY created_utc, id LIMIT 1";
            findSeries.Parameters.Add("$symbol", SqliteType.Text);
            findSeries.Parameters.Add("$interval", SqliteType.Text);
            findSeries.Prepare();

            using var insertSeries = connection.CreateCommand();
            insertSeries.Transaction = transaction;
            insertSeries.CommandText = "INSERT INTO bar_series (id, symbol, interval, series_key, created_utc) VALUES ($id, $symbol, $interval, $key, $created)";
            insertSeries.Parameters.Add("$id", SqliteType.Text);
            insertSeries.Parameters.Add("$symbol", SqliteType.Text);
            insertSeries.Parameters.Add("$interval", SqliteType.Text);
            insertSeries.Parameters.Add("$key", SqliteType.Text);
            insertSeries.Parameters.Add("$created", SqliteType.Text);
            insertSeries.Prepare();

            using var linkSeries = connection.CreateCommand();
            linkSeries.Transaction = transaction;
            linkSeries.CommandText = "INSERT OR IGNORE INTO journal_bar_series (journal_id, series_id) VALUES ($journal, $series)";
            linkSeries.Parameters.Add("$journal", SqliteType.Text);
            linkSeries.Parameters.Add("$series", SqliteType.Text);
            linkSeries.Prepare();

            using var insertBar = connection.CreateCommand();
            insertBar.Transaction = transaction;
            insertBar.CommandText = "INSERT OR IGNORE INTO bars (id, series_id, import_batch_id, event_utc, open, high, low, close, volume, number_of_trades, bid_volume, ask_volume) VALUES ($id, $series, $batch, $event, $open, $high, $low, $close, $volume, $numberOfTrades, $bidVolume, $askVolume)";
            insertBar.Parameters.Add("$id", SqliteType.Text);
            insertBar.Parameters.Add("$series", SqliteType.Text);
            insertBar.Parameters.Add("$batch", SqliteType.Text);
            insertBar.Parameters.Add("$event", SqliteType.Text);
            insertBar.Parameters.Add("$open", SqliteType.Text);
            insertBar.Parameters.Add("$high", SqliteType.Text);
            insertBar.Parameters.Add("$low", SqliteType.Text);
            insertBar.Parameters.Add("$close", SqliteType.Text);
            insertBar.Parameters.Add("$volume", SqliteType.Integer);
            insertBar.Parameters.Add("$numberOfTrades", SqliteType.Integer);
            insertBar.Parameters.Add("$bidVolume", SqliteType.Integer);
            insertBar.Parameters.Add("$askVolume", SqliteType.Integer);
            insertBar.Prepare();

            using var findExistingBar = connection.CreateCommand();
            findExistingBar.Transaction = transaction;
            findExistingBar.CommandText = "SELECT id FROM bars WHERE series_id = $series AND event_utc = $event";
            findExistingBar.Parameters.Add("$series", SqliteType.Text);
            findExistingBar.Parameters.Add("$event", SqliteType.Text);
            findExistingBar.Prepare();

            using var linkBarImport = connection.CreateCommand();
            linkBarImport.Transaction = transaction;
            linkBarImport.CommandText = "INSERT OR IGNORE INTO bar_imports (import_batch_id, bar_id) VALUES ($batch, $bar)";
            linkBarImport.Parameters.Add("$batch", SqliteType.Text);
            linkBarImport.Parameters.Add("$bar", SqliteType.Text);
            linkBarImport.Prepare();

            var seriesIds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalRows++;
                var bar = record.Bar;
                if (bar is null)
                {
                    newRows++;
                    continue;
                }

                var seriesKey = $"{bar.Symbol}\u001f{bar.Interval}";
                if (!seriesIds.TryGetValue(seriesKey, out var seriesId))
                {
                    findSeries.Parameters["$symbol"].Value = bar.Symbol;
                    findSeries.Parameters["$interval"].Value = bar.Interval;
                    seriesId = findSeries.ExecuteScalar() as string ?? string.Empty;
                    if (string.IsNullOrEmpty(seriesId))
                    {
                        seriesId = Guid.NewGuid().ToString("D");
                        insertSeries.Parameters["$id"].Value = seriesId;
                        insertSeries.Parameters["$symbol"].Value = bar.Symbol;
                        insertSeries.Parameters["$interval"].Value = bar.Interval;
                        insertSeries.Parameters["$key"].Value = seriesKey;
                        insertSeries.Parameters["$created"].Value = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                        insertSeries.ExecuteNonQuery();
                    }

                    linkSeries.Parameters["$journal"].Value = journalId.ToString("D");
                    linkSeries.Parameters["$series"].Value = seriesId;
                    linkSeries.ExecuteNonQuery();
                    seriesIds.Add(seriesKey, seriesId);
                }

                var eventText = bar.EventUtc.ToString("O", CultureInfo.InvariantCulture);
                var barId = Guid.NewGuid().ToString("D");
                insertBar.Parameters["$id"].Value = barId;
                insertBar.Parameters["$series"].Value = seriesId;
                insertBar.Parameters["$batch"].Value = batchId.ToString("D");
                insertBar.Parameters["$event"].Value = eventText;
                insertBar.Parameters["$open"].Value = NumberFormat.Decimal(bar.Open);
                insertBar.Parameters["$high"].Value = NumberFormat.Decimal(bar.High);
                insertBar.Parameters["$low"].Value = NumberFormat.Decimal(bar.Low);
                insertBar.Parameters["$close"].Value = NumberFormat.Decimal(bar.Close);
                insertBar.Parameters["$volume"].Value = bar.Volume.HasValue ? bar.Volume.Value : DBNull.Value;
                insertBar.Parameters["$numberOfTrades"].Value = bar.NumberOfTrades.HasValue ? bar.NumberOfTrades.Value : DBNull.Value;
                insertBar.Parameters["$bidVolume"].Value = bar.BidVolume.HasValue ? bar.BidVolume.Value : DBNull.Value;
                insertBar.Parameters["$askVolume"].Value = bar.AskVolume.HasValue ? bar.AskVolume.Value : DBNull.Value;
                if (insertBar.ExecuteNonQuery() == 0)
                {
                    findExistingBar.Parameters["$series"].Value = seriesId;
                    findExistingBar.Parameters["$event"].Value = eventText;
                    barId = findExistingBar.ExecuteScalar() as string ?? throw new InvalidOperationException("The existing bar could not be resolved after deduplication.");
                    if (JournalHasBarImport(connection, transaction, journalId, barId))
                    {
                        duplicateRows++;
                        continue;
                    }
                }

                newRows++;
                AddMarketFeatureDirtyRange(dirtyBySymbol, bar);
                linkBarImport.Parameters["$batch"].Value = batchId.ToString("D");
                linkBarImport.Parameters["$bar"].Value = barId;
                linkBarImport.ExecuteNonQuery();
            }

            warnings = getWarnings();
            var messages = warnings.ToList();
            messages.Add($"Source timezone: {TimeZoneCatalog.CanonicalId(sourceTimeZone)}.");
            using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE import_batches SET total_rows = $total, new_rows = $new, duplicate_rows = $duplicates, message = $message WHERE id = $id";
                update.Parameters.AddWithValue("$total", totalRows);
                update.Parameters.AddWithValue("$new", newRows);
                update.Parameters.AddWithValue("$duplicates", duplicateRows);
                update.Parameters.AddWithValue("$message", string.Join(" ", messages));
                update.Parameters.AddWithValue("$id", batchId.ToString("D"));
                update.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        MarkMarketFeatureDirty(ToMarketFeatureDirtyRanges(dirtyBySymbol));
        var batchResult = GetImport(batchId) ?? throw new InvalidOperationException("The import batch could not be read after commit.");
        return new ImportResult
        {
            Batch = batchResult,
            Warnings = warnings,
            ResolvedBarInterval = interval,
            ResolvedTimeZone = TimeZoneCatalog.CanonicalId(sourceTimeZone)
        };
    }

    public void RemoveImportBatch(Guid batchId)
    {
        Guid? journalId = null;
        string? sourceType = null;
        using (var connection = OpenConnection())
        {
            using var lookup = connection.CreateCommand();
            lookup.CommandText = "SELECT journal_id, source_type FROM import_batches WHERE id = $id";
            lookup.Parameters.AddWithValue("$id", batchId.ToString("D"));
            using var reader = lookup.ExecuteReader();
            if (reader.Read())
            {
                journalId = Guid.Parse(reader.GetString(0));
                sourceType = reader.GetString(1);
            }
        }
        if (!journalId.HasValue) return;

        // Direct-trade sources never contribute fills, so removing them cannot change fill-derived trades.
        var rebuilds = sourceType is not (TradeFoundryConstants.TradingViewStrategy or TradeFoundryConstants.NinjaTraderTrades);
        var groupingPolicy = GetJournal(journalId.Value)?.GroupingPolicy ?? "flat_to_flat";
        using (var connection = OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            // Everything the rebuild needs to recognize surviving trades is read before the rows go away.
            var previous = rebuilds ? ReadDerivedTradeIdentities(connection, transaction, journalId.Value) : Array.Empty<DerivedTradeIdentity>();
            var setupSnapshots = rebuilds ? SnapshotDerivedTradeSetups(connection, transaction, journalId.Value) : Array.Empty<DerivedTradeSetupSnapshot>();
            var affected = ReadReviewKeysForImport(connection, transaction, journalId.Value, batchId).ToHashSet(StringComparer.Ordinal);
            if (rebuilds) affected.UnionWith(ReplayMembership(previous, ReadFills(connection, transaction, journalId.Value), batchId));

            foreach (var sql in new[]
            {
                "DELETE FROM trade_fill_allocations WHERE trade_id IN (SELECT id FROM trades WHERE import_batch_id = $batch)",
                "DELETE FROM trades WHERE import_batch_id = $batch",
                "DELETE FROM order_events WHERE import_batch_id = $batch",
                "DELETE FROM account_balance_events WHERE import_batch_id = $batch",
                "DELETE FROM benchmark_points WHERE import_batch_id = $batch",
                "DELETE FROM fills WHERE import_batch_id = $batch",
                // Bar rows are shared market data. They must survive removal of
                // one journal's import so other journals can continue to use them.
                "DELETE FROM raw_records WHERE import_batch_id = $batch",
                "DELETE FROM import_batches WHERE id = $batch"
            })
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
                command.ExecuteNonQuery();
            }

            if (rebuilds) affected.ExceptWith(RebuildDerivedTrades(connection, transaction, journalId.Value, groupingPolicy, previous, setupSnapshots));
            // What is left had every one of its fills, or its direct row, removed with the import.
            foreach (var reviewKey in affected)
                RemoveTradeReviewForSource(connection, transaction, journalId.Value, reviewKey);
            transaction.Commit();
        }
        OrderEventsChanged();
    }

    /// <summary>Counts trades whose pairing came from the source application rather than TradeFoundry's grouping.</summary>
    public (int SourceDefined, int Total) CountSourceDefinedTrades(Guid journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(SUM(CASE WHEN grouping_policy = $grouping THEN 1 ELSE 0 END), 0), COUNT(*) FROM trades WHERE journal_id = $journal";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$grouping", TradeFoundryConstants.SourceDefinedGrouping);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture)) : (0, 0);
    }

    public void RebuildFlatTrades(Guid journalId, string groupingPolicy)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        RebuildDerivedTrades(connection, transaction, journalId, groupingPolicy,
            ReadDerivedTradeIdentities(connection, transaction, journalId),
            SnapshotDerivedTradeSetups(connection, transaction, journalId));
        transaction.Commit();
    }

    /// <summary>Returns the previous review keys that still belong to a trade.</summary>
    private static IReadOnlySet<string> RebuildDerivedTrades(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string groupingPolicy, IReadOnlyList<DerivedTradeIdentity> previous, IReadOnlyList<DerivedTradeSetupSnapshot> setupSnapshots)
    {
        using (var deleteAllocations = connection.CreateCommand())
        {
            deleteAllocations.Transaction = transaction;
            deleteAllocations.CommandText = "DELETE FROM trade_fill_allocations WHERE trade_id IN (SELECT id FROM trades WHERE journal_id = $journal AND source_type = $source)";
            deleteAllocations.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            deleteAllocations.Parameters.AddWithValue("$source", DerivedFillSource);
            deleteAllocations.ExecuteNonQuery();
        }
        using (var deleteTrades = connection.CreateCommand())
        {
            deleteTrades.Transaction = transaction;
            deleteTrades.CommandText = "DELETE FROM trades WHERE journal_id = $journal AND source_type = $source";
            deleteTrades.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            deleteTrades.Parameters.AddWithValue("$source", DerivedFillSource);
            deleteTrades.ExecuteNonQuery();
        }

        var positions = BuildPositions(ReadFills(connection, transaction, journalId));
        var orderLifecycles = BuildOrderLifecycles(ReadOrderEvents(connection, transaction, journalId));
        var assignment = AssignReviewKeys(connection, transaction, journalId, groupingPolicy, previous, positions);
        for (var index = 0; index < positions.Count; index++)
            InsertDerivedTrade(connection, transaction, journalId, positions[index], groupingPolicy, index + 1, assignment.Keys[index], orderLifecycles);

        RestoreDerivedTradeSetups(connection, transaction, journalId, setupSnapshots);
        return assignment.SurvivingKeys;
    }

    /// <summary>Flat-to-flat positions, closed ones in closing order followed by the ones still open.</summary>
    private static List<PositionState> BuildPositions(IEnumerable<Fill> fills)
    {
        var positions = new List<PositionState>();
        var states = new Dictionary<string, PositionState>(StringComparer.OrdinalIgnoreCase);
        foreach (var fill in fills)
        {
            if (fill.Quantity <= 0 || string.IsNullOrWhiteSpace(fill.Symbol)) continue;
            var signed = IsBuy(fill.Side) ? fill.Quantity : -fill.Quantity;
            var key = $"{fill.Account}\u001f{fill.Symbol}";
            states.TryGetValue(key, out var state);
            var remaining = Math.Abs(signed);
            while (remaining > 0)
            {
                if (state is null)
                {
                    state = PositionState.Start(fill, Math.Sign(signed), remaining);
                    states[key] = state;
                    remaining = 0;
                    continue;
                }

                var sameDirection = Math.Sign(state.SignedQuantity) == Math.Sign(signed);
                if (sameDirection)
                {
                    state.AddOpening(fill, remaining);
                    remaining = 0;
                    continue;
                }

                var closing = Math.Min(state.OpenQuantity, remaining);
                state.Close(fill, closing);
                remaining -= closing;
                if (state.OpenQuantity == 0)
                {
                    positions.Add(state);
                    state = null;
                    states.Remove(key);
                }
                if (remaining > 0)
                {
                    state = PositionState.Start(ScaleFill(fill, remaining), Math.Sign(signed), remaining);
                    states[key] = state;
                    remaining = 0;
                }
            }
        }

        positions.AddRange(states.Values);
        return positions;
    }

    private const string TradeDateSql = "(CASE WHEN t.status = 'closed' AND t.exit_utc IS NOT NULL THEN t.exit_utc ELSE t.entry_utc END)";

    /// <summary>SQL for the journal filter: the trade's review timestamp inside the half-open UTC window, plus direction and instruments.</summary>
    private static string TradeScopeSql(JournalFilterScope? scope)
    {
        if (scope is null || !scope.IsActive) return string.Empty;
        var sql = string.Empty;
        if (scope.StartUtc.HasValue) sql += $" AND {TradeDateSql} >= $filterStart";
        if (scope.EndUtcExclusive.HasValue) sql += $" AND {TradeDateSql} < $filterEnd";
        if (scope.Side is not null) sql += " AND t.direction = $filterSide COLLATE NOCASE";
        if (scope.Instruments.Count > 0) sql += $" AND UPPER(TRIM(t.instrument)) IN ({string.Join(", ", scope.Instruments.Select((_, index) => $"$filterInstrument{index}"))})";
        return sql;
    }

    private static void AddTradeScopeParameters(SqliteCommand command, JournalFilterScope? scope)
    {
        if (scope is null || !scope.IsActive) return;
        if (scope.StartUtc.HasValue) command.Parameters.AddWithValue("$filterStart", scope.StartUtc.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        if (scope.EndUtcExclusive.HasValue) command.Parameters.AddWithValue("$filterEnd", scope.EndUtcExclusive.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        if (scope.Side is not null) command.Parameters.AddWithValue("$filterSide", scope.Side);
        for (var index = 0; index < scope.Instruments.Count; index++) command.Parameters.AddWithValue($"$filterInstrument{index}", scope.Instruments[index]);
    }

    /// <summary>The instrument codes this journal has trades in, for the journal filter's instrument picker.</summary>
    public IReadOnlyList<string> GetTradeInstruments(Guid journalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT UPPER(TRIM(instrument)) FROM trades WHERE journal_id = $journal AND TRIM(instrument) <> '' ORDER BY 1";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var instruments = new List<string>();
        while (reader.Read()) instruments.Add(reader.GetString(0));
        return instruments;
    }

    private static void AddTradeFilter(List<string> filters, SqliteCommand command, TradeQuery query)
    {
        var scopeSql = TradeScopeSql(query.Scope);
        if (scopeSql.Length > 0)
        {
            filters.Add(scopeSql[" AND ".Length..]);
            AddTradeScopeParameters(command, query.Scope);
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            filters.Add("(t.symbol LIKE $search OR t.instrument LIKE $search OR t.account LIKE $search OR t.direction LIKE $search OR t.status LIKE $search OR t.strategy LIKE $search OR t.entry_name LIKE $search OR t.exit_name LIKE $search)");
            command.Parameters.AddWithValue("$search", $"%{query.Search.Trim()}%");
        }
        if (!string.IsNullOrWhiteSpace(query.Symbol))
        {
            filters.Add("t.symbol = $symbol");
            command.Parameters.AddWithValue("$symbol", query.Symbol.Trim());
        }
        if (!string.IsNullOrWhiteSpace(query.Direction))
        {
            filters.Add("t.direction = $direction");
            command.Parameters.AddWithValue("$direction", query.Direction.Trim());
        }
        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            filters.Add("t.status = $status");
            command.Parameters.AddWithValue("$status", query.Status.Trim());
        }
    }

    private static bool IsBuy(string side) => side.Equals("Buy", StringComparison.OrdinalIgnoreCase) || side.Equals("Long", StringComparison.OrdinalIgnoreCase) || side.Equals("Buy to Open", StringComparison.OrdinalIgnoreCase);

    private static bool InsertFill(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid batchId, FillDraft fill)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO fills (id, journal_id, import_batch_id, source_type, source_key, activity_type, order_action_source, event_utc, transaction_utc, source_time_text, symbol, account, side, quantity, price, price2, filled_quantity, open_close, order_type, order_status, parent_order_id, high, low, note, position_quantity, order_id, service_order_id, exchange_order_id, fill_execution_id, client_order_id, time_in_force, username, is_automated, account_balance, fees, exchange_fee_per_contract, nfa_fee_per_contract, clearing_fee_per_contract, row_number, instrument, point_value, tick_size, source_timeframe) VALUES ($id, $journal, $batch, $source, $key, $activity, $orderActionSource, $event, $transaction, $sourceTime, $symbol, $account, $side, $quantity, $price, $price2, $filledQuantity, $openClose, $orderType, $orderStatus, $parent, $high, $low, $note, $position, $order, $serviceOrder, $exchangeOrder, $fillExecution, $clientOrder, $timeInForce, $username, $automated, $accountBalance, $fees, $exchangeFee, $nfaFee, $clearingFee, $row, $instrument, $pointValue, $tickSize, $sourceTimeframe)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        command.Parameters.AddWithValue("$source", fill.SourceType);
        command.Parameters.AddWithValue("$key", fill.SourceKey);
        command.Parameters.AddWithValue("$activity", fill.ActivityType);
        command.Parameters.AddWithValue("$orderActionSource", fill.OrderActionSource);
        command.Parameters.AddWithValue("$event", fill.EventUtc.ToString("O", CultureInfo.InvariantCulture));
        AddNullable(command, "$transaction", fill.TransactionUtc);
        command.Parameters.AddWithValue("$sourceTime", fill.SourceTimeText);
        command.Parameters.AddWithValue("$symbol", fill.Symbol);
        command.Parameters.AddWithValue("$account", fill.Account);
        command.Parameters.AddWithValue("$side", fill.Side);
        command.Parameters.AddWithValue("$quantity", fill.Quantity);
        command.Parameters.AddWithValue("$price", NumberFormat.Decimal(fill.Price));
        AddNullable(command, "$price2", fill.Price2);
        AddNullable(command, "$filledQuantity", fill.FilledQuantity);
        command.Parameters.AddWithValue("$openClose", fill.OpenClose);
        command.Parameters.AddWithValue("$orderType", fill.OrderType);
        command.Parameters.AddWithValue("$orderStatus", fill.OrderStatus);
        command.Parameters.AddWithValue("$parent", fill.ParentOrderId);
        AddNullable(command, "$high", fill.High);
        AddNullable(command, "$low", fill.Low);
        command.Parameters.AddWithValue("$note", fill.Note);
        AddNullable(command, "$position", fill.PositionQuantity);
        command.Parameters.AddWithValue("$order", fill.OrderId);
        command.Parameters.AddWithValue("$serviceOrder", fill.ServiceOrderId);
        command.Parameters.AddWithValue("$exchangeOrder", fill.ExchangeOrderId);
        command.Parameters.AddWithValue("$fillExecution", fill.FillExecutionId);
        command.Parameters.AddWithValue("$clientOrder", fill.ClientOrderId);
        command.Parameters.AddWithValue("$timeInForce", fill.TimeInForce);
        command.Parameters.AddWithValue("$username", fill.Username);
        AddNullable(command, "$automated", fill.IsAutomated.HasValue ? (fill.IsAutomated.Value ? 1 : 0) : null);
        AddNullable(command, "$accountBalance", fill.AccountBalance);
        command.Parameters.AddWithValue("$fees", NumberFormat.Decimal(fill.Fees));
        AddNullable(command, "$exchangeFee", fill.ExchangeFeePerContract);
        AddNullable(command, "$nfaFee", fill.NfaFeePerContract);
        AddNullable(command, "$clearingFee", fill.ClearingFeePerContract);
        command.Parameters.AddWithValue("$row", fill.RowNumber);
        command.Parameters.AddWithValue("$instrument", fill.Instrument);
        command.Parameters.AddWithValue("$pointValue", NumberFormat.Decimal(fill.PointValue));
        command.Parameters.AddWithValue("$tickSize", NumberFormat.Decimal(fill.TickSize));
        command.Parameters.AddWithValue("$sourceTimeframe", fill.SourceTimeframe);
        return command.ExecuteNonQuery() > 0;
    }

    private static bool InsertOrderEvent(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid batchId, OrderEventDraft orderEvent)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO order_events (id, journal_id, import_batch_id, source_type, source_key, order_action_source, event_utc, transaction_utc, source_time_text, symbol, account, internal_order_id, service_order_id, parent_order_id, exchange_order_id, fill_execution_id, order_type, order_status, side, open_close, price, price2, quantity, filled_quantity, fill_price, position_quantity, note, client_order_id, time_in_force, username, is_automated, fees, row_number, instrument) VALUES ($id, $journal, $batch, $source, $key, $orderActionSource, $event, $transaction, $sourceTime, $symbol, $account, $internal, $serviceOrder, $parent, $exchange, $fillExecution, $orderType, $orderStatus, $side, $openClose, $price, $price2, $quantity, $filledQuantity, $fillPrice, $position, $note, $clientOrder, $timeInForce, $username, $automated, $fees, $row, $instrument)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        command.Parameters.AddWithValue("$source", orderEvent.SourceType);
        command.Parameters.AddWithValue("$key", orderEvent.SourceKey);
        command.Parameters.AddWithValue("$orderActionSource", orderEvent.OrderActionSource);
        command.Parameters.AddWithValue("$event", orderEvent.EventUtc.ToString("O", CultureInfo.InvariantCulture));
        AddNullable(command, "$transaction", orderEvent.TransactionUtc);
        command.Parameters.AddWithValue("$sourceTime", orderEvent.SourceTimeText);
        command.Parameters.AddWithValue("$symbol", orderEvent.Symbol);
        command.Parameters.AddWithValue("$account", orderEvent.Account);
        command.Parameters.AddWithValue("$internal", orderEvent.InternalOrderId);
        command.Parameters.AddWithValue("$serviceOrder", orderEvent.ServiceOrderId);
        command.Parameters.AddWithValue("$parent", orderEvent.ParentOrderId);
        command.Parameters.AddWithValue("$exchange", orderEvent.ExchangeOrderId);
        command.Parameters.AddWithValue("$fillExecution", orderEvent.FillExecutionId);
        command.Parameters.AddWithValue("$orderType", orderEvent.OrderType);
        command.Parameters.AddWithValue("$orderStatus", orderEvent.OrderStatus);
        command.Parameters.AddWithValue("$side", orderEvent.Side);
        command.Parameters.AddWithValue("$openClose", orderEvent.OpenClose);
        AddNullable(command, "$price", orderEvent.Price);
        AddNullable(command, "$price2", orderEvent.Price2);
        AddNullable(command, "$quantity", orderEvent.Quantity);
        AddNullable(command, "$filledQuantity", orderEvent.FilledQuantity);
        AddNullable(command, "$fillPrice", orderEvent.FillPrice);
        AddNullable(command, "$position", orderEvent.PositionQuantity);
        command.Parameters.AddWithValue("$note", orderEvent.Note);
        command.Parameters.AddWithValue("$clientOrder", orderEvent.ClientOrderId);
        command.Parameters.AddWithValue("$timeInForce", orderEvent.TimeInForce);
        command.Parameters.AddWithValue("$username", orderEvent.Username);
        AddNullable(command, "$automated", orderEvent.IsAutomated.HasValue ? (orderEvent.IsAutomated.Value ? 1 : 0) : null);
        command.Parameters.AddWithValue("$fees", NumberFormat.Decimal(orderEvent.Fees));
        command.Parameters.AddWithValue("$row", orderEvent.RowNumber);
        command.Parameters.AddWithValue("$instrument", orderEvent.Instrument);
        return command.ExecuteNonQuery() > 0;
    }

    private static void InsertAccountBalanceEvent(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid batchId, AccountBalanceDraft balance)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO account_balance_events (id, journal_id, import_batch_id, source_type, source_key, event_utc, transaction_utc, source_time_text, account, balance, note, row_number) VALUES ($id, $journal, $batch, $source, $key, $event, $transaction, $sourceTime, $account, $balance, $note, $row)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        command.Parameters.AddWithValue("$source", balance.SourceType);
        command.Parameters.AddWithValue("$key", balance.SourceKey);
        command.Parameters.AddWithValue("$event", balance.EventUtc.ToString("O", CultureInfo.InvariantCulture));
        AddNullable(command, "$transaction", balance.TransactionUtc);
        command.Parameters.AddWithValue("$sourceTime", balance.SourceTimeText);
        command.Parameters.AddWithValue("$account", balance.Account);
        AddNullable(command, "$balance", balance.Balance);
        command.Parameters.AddWithValue("$note", balance.Note);
        command.Parameters.AddWithValue("$row", balance.RowNumber);
        command.ExecuteNonQuery();
    }

    private static void InsertBenchmarkPoint(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid batchId, BenchmarkPointDraft benchmark)
    {
        var seriesKey = $"{journalId:D}\u001f{benchmark.Symbol}\u001f1d";
        var seriesId = string.Empty;
        using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT id FROM benchmark_series WHERE series_key = $key";
            find.Parameters.AddWithValue("$key", seriesKey);
            seriesId = find.ExecuteScalar() as string ?? string.Empty;
        }
        if (string.IsNullOrEmpty(seriesId))
        {
            seriesId = Guid.NewGuid().ToString("D");
            using var insertSeries = connection.CreateCommand();
            insertSeries.Transaction = transaction;
            insertSeries.CommandText = "INSERT INTO benchmark_series (id, journal_id, symbol, interval, series_key, created_utc) VALUES ($id, $journal, $symbol, '1d', $key, $created)";
            insertSeries.Parameters.AddWithValue("$id", seriesId);
            insertSeries.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            insertSeries.Parameters.AddWithValue("$symbol", benchmark.Symbol);
            insertSeries.Parameters.AddWithValue("$key", seriesKey);
            insertSeries.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            insertSeries.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO benchmark_points (id, journal_id, series_id, import_batch_id, source_type, source_key, event_utc, value, source_time_text, row_number) VALUES ($id, $journal, $series, $batch, $source, $key, $event, $value, $sourceTime, $row)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$series", seriesId);
        command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        command.Parameters.AddWithValue("$source", benchmark.SourceType);
        command.Parameters.AddWithValue("$key", benchmark.SourceKey);
        command.Parameters.AddWithValue("$event", benchmark.EventUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$value", NumberFormat.Decimal(benchmark.Value));
        command.Parameters.AddWithValue("$sourceTime", benchmark.SourceTimeText);
        command.Parameters.AddWithValue("$row", benchmark.RowNumber);
        command.ExecuteNonQuery();
    }

    private static string EnsureDownloadedBenchmarkSeries(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string symbol, string provider, string sourceUrl)
    {
        var seriesKey = $"{journalId:D}\u001f{symbol}\u001f1d\u001f{provider}";
        using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = "SELECT id FROM benchmark_series WHERE series_key = $key";
            find.Parameters.AddWithValue("$key", seriesKey);
            if (find.ExecuteScalar() is string existingId)
            {
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE benchmark_series SET provider = $provider, source_url = $sourceUrl WHERE id = $id";
                update.Parameters.AddWithValue("$provider", provider);
                update.Parameters.AddWithValue("$sourceUrl", sourceUrl);
                update.Parameters.AddWithValue("$id", existingId);
                update.ExecuteNonQuery();
                return existingId;
            }
        }

        var seriesId = Guid.NewGuid().ToString("D");
        using var insertSeries = connection.CreateCommand();
        insertSeries.Transaction = transaction;
        insertSeries.CommandText = "INSERT INTO benchmark_series (id, journal_id, symbol, interval, series_key, created_utc, provider, source_url) VALUES ($id, $journal, $symbol, '1d', $key, $created, $provider, $sourceUrl)";
        insertSeries.Parameters.AddWithValue("$id", seriesId);
        insertSeries.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        insertSeries.Parameters.AddWithValue("$symbol", symbol);
        insertSeries.Parameters.AddWithValue("$key", seriesKey);
        insertSeries.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        insertSeries.Parameters.AddWithValue("$provider", provider);
        insertSeries.Parameters.AddWithValue("$sourceUrl", sourceUrl);
        insertSeries.ExecuteNonQuery();
        return seriesId;
    }

    private static bool InsertDirectTrade(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid batchId, ImportedTradeDraft draft, string groupingPolicy)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO trades (id, journal_id, import_batch_id, source_type, source_key, grouping_policy, sequence, symbol, account, direction, entry_utc, exit_utc, entry_price, exit_price, quantity, closed_quantity, gross_points, average_points, gross_pnl, exchange_fees, nfa_fees, clearing_fees, fees, net_pnl, mae_points, mfe_points, point_value, tick_size, initial_stop_price, initial_target_price, initial_risk_points, initial_risk_currency, r_multiple, exit_type, entry_order_price, exit_order_price, entry_chase_points, exit_chase_points, status, note, created_utc, instrument, review_key, source_timeframe, strategy, entry_name, exit_name) VALUES ($id, $journal, $batch, $source, $key, $grouping, $sequence, $symbol, $account, $direction, $entry, $exit, $entryPrice, $exitPrice, $quantity, $closed, $grossPoints, $averagePoints, $grossPnl, $exchangeFees, $nfaFees, $clearingFees, $fees, $netPnl, $mae, $mfe, $pointValue, $tickSize, $initialStop, $initialTarget, $initialRiskPoints, $initialRiskCurrency, $rMultiple, $exitType, NULL, NULL, NULL, NULL, $status, $note, $created, $instrument, $reviewKey, $sourceTimeframe, $strategy, $entryName, $exitName)";
        var quantity = Math.Max(1, draft.Quantity);
        var averagePoints = quantity == 0 ? 0m : draft.GrossPoints / quantity;
        var instrument = string.IsNullOrWhiteSpace(draft.Instrument) ? InstrumentCatalog.ExtractRoot(draft.Symbol) : draft.Instrument;
        var fallback = InstrumentCatalog.Resolve(instrument);
        var pointValue = draft.PointValue > 0m ? draft.PointValue : fallback.PointValue;
        var tickSize = draft.TickSize > 0m ? draft.TickSize : fallback.TickSize;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        command.Parameters.AddWithValue("$source", draft.SourceType);
        command.Parameters.AddWithValue("$key", draft.SourceKey);
        command.Parameters.AddWithValue("$grouping", groupingPolicy);
        command.Parameters.AddWithValue("$sequence", Math.Max(0, draft.Sequence));
        command.Parameters.AddWithValue("$symbol", draft.Symbol);
        command.Parameters.AddWithValue("$account", draft.Account);
        command.Parameters.AddWithValue("$direction", draft.Direction);
        command.Parameters.AddWithValue("$entry", draft.EntryUtc.ToString("O", CultureInfo.InvariantCulture));
        AddNullable(command, "$exit", draft.ExitUtc);
        command.Parameters.AddWithValue("$entryPrice", NumberFormat.Decimal(draft.EntryPrice));
        AddNullable(command, "$exitPrice", draft.ExitPrice);
        command.Parameters.AddWithValue("$quantity", quantity);
        command.Parameters.AddWithValue("$closed", quantity);
        command.Parameters.AddWithValue("$grossPoints", NumberFormat.Decimal(draft.GrossPoints));
        command.Parameters.AddWithValue("$averagePoints", NumberFormat.Decimal(averagePoints));
        command.Parameters.AddWithValue("$grossPnl", NumberFormat.Decimal(draft.GrossPnl));
        command.Parameters.AddWithValue("$exchangeFees", NumberFormat.Decimal(draft.ExchangeFees));
        command.Parameters.AddWithValue("$nfaFees", NumberFormat.Decimal(draft.NfaFees));
        command.Parameters.AddWithValue("$clearingFees", NumberFormat.Decimal(draft.ClearingFees));
        command.Parameters.AddWithValue("$fees", NumberFormat.Decimal(draft.Fees));
        command.Parameters.AddWithValue("$netPnl", NumberFormat.Decimal(draft.NetPnl));
        command.Parameters.AddWithValue("$pointValue", NumberFormat.Decimal(pointValue));
        command.Parameters.AddWithValue("$tickSize", NumberFormat.Decimal(tickSize));
        AddNullable(command, "$initialStop", draft.InitialStopPrice);
        AddNullable(command, "$initialTarget", draft.InitialTargetPrice);
        AddNullable(command, "$initialRiskPoints", draft.InitialRiskPoints);
        AddNullable(command, "$initialRiskCurrency", draft.InitialRiskCurrency);
        AddNullable(command, "$rMultiple", draft.RMultiple);
        command.Parameters.AddWithValue("$exitType", draft.ExitType);
        command.Parameters.AddWithValue("$status", draft.ExitUtc.HasValue ? "closed" : "open");
        command.Parameters.AddWithValue("$note", draft.Note);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$instrument", instrument);
        command.Parameters.AddWithValue("$reviewKey", CreateTradeReviewKey(journalId, draft.SourceType, draft.SourceKey, groupingPolicy, draft.Account, draft.Symbol, draft.Direction));
        command.Parameters.AddWithValue("$sourceTimeframe", draft.SourceTimeframe);
        AddNullable(command, "$mae", draft.MaePoints);
        AddNullable(command, "$mfe", draft.MfePoints);
        command.Parameters.AddWithValue("$strategy", draft.Strategy);
        command.Parameters.AddWithValue("$entryName", draft.EntryName);
        command.Parameters.AddWithValue("$exitName", draft.ExitName);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>Whether an earlier batch of this journal already supplied this bar, which is how bar duplicates are counted.</summary>
    private static bool JournalHasBarImport(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string barId)
    {
        using var seen = connection.CreateCommand();
        seen.Transaction = transaction;
        seen.CommandText = "SELECT EXISTS(SELECT 1 FROM bar_imports bi JOIN import_batches b ON b.id = bi.import_batch_id WHERE bi.bar_id = $bar AND b.journal_id = $journal)";
        seen.Parameters.AddWithValue("$bar", barId);
        seen.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        return Convert.ToInt64(seen.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Inserts or links one bar; returns false when this journal already supplied it.</summary>
    private static bool InsertBar(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid batchId, BarDraft bar)
    {
        var seriesKey = $"{bar.Symbol}\u001f{bar.Interval}";
        var seriesId = string.Empty;
        using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            // Bar series are market data, not journal-owned evidence. Reuse one
            // series for every journal that imports or views the same symbol.
            find.CommandText = "SELECT id FROM bar_series WHERE symbol = $symbol AND interval = $interval ORDER BY created_utc, id LIMIT 1";
            find.Parameters.AddWithValue("$symbol", bar.Symbol);
            find.Parameters.AddWithValue("$interval", bar.Interval);
            seriesId = find.ExecuteScalar() as string ?? string.Empty;
        }
        if (string.IsNullOrEmpty(seriesId))
        {
            seriesId = Guid.NewGuid().ToString("D");
            using var insertSeries = connection.CreateCommand();
            insertSeries.Transaction = transaction;
            insertSeries.CommandText = "INSERT INTO bar_series (id, symbol, interval, series_key, created_utc) VALUES ($id, $symbol, $interval, $key, $created)";
            insertSeries.Parameters.AddWithValue("$id", seriesId);
            insertSeries.Parameters.AddWithValue("$symbol", bar.Symbol);
            insertSeries.Parameters.AddWithValue("$interval", bar.Interval);
            insertSeries.Parameters.AddWithValue("$key", seriesKey);
            insertSeries.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            insertSeries.ExecuteNonQuery();
        }
        using (var link = connection.CreateCommand())
        {
            link.Transaction = transaction;
            link.CommandText = "INSERT OR IGNORE INTO journal_bar_series (journal_id, series_id) VALUES ($journal, $series)";
            link.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            link.Parameters.AddWithValue("$series", seriesId);
            link.ExecuteNonQuery();
        }
        var eventText = bar.EventUtc.ToString("O", CultureInfo.InvariantCulture);
        var barId = Guid.NewGuid().ToString("D");
        var insertedBar = false;
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO bars (id, series_id, import_batch_id, event_utc, open, high, low, close, volume, number_of_trades, bid_volume, ask_volume) VALUES ($id, $series, $batch, $event, $open, $high, $low, $close, $volume, $numberOfTrades, $bidVolume, $askVolume)";
            insert.Parameters.AddWithValue("$id", barId);
            insert.Parameters.AddWithValue("$series", seriesId);
            insert.Parameters.AddWithValue("$batch", batchId.ToString("D"));
            insert.Parameters.AddWithValue("$event", eventText);
            insert.Parameters.AddWithValue("$open", NumberFormat.Decimal(bar.Open));
            insert.Parameters.AddWithValue("$high", NumberFormat.Decimal(bar.High));
            insert.Parameters.AddWithValue("$low", NumberFormat.Decimal(bar.Low));
            insert.Parameters.AddWithValue("$close", NumberFormat.Decimal(bar.Close));
            AddNullable(insert, "$volume", bar.Volume);
            AddNullable(insert, "$numberOfTrades", bar.NumberOfTrades);
            AddNullable(insert, "$bidVolume", bar.BidVolume);
            AddNullable(insert, "$askVolume", bar.AskVolume);
            insertedBar = insert.ExecuteNonQuery() > 0;
            if (!insertedBar)
            {
                using var existing = connection.CreateCommand();
                existing.Transaction = transaction;
                existing.CommandText = "SELECT id FROM bars WHERE series_id = $series AND event_utc = $event";
                existing.Parameters.AddWithValue("$series", seriesId);
                existing.Parameters.AddWithValue("$event", eventText);
                barId = existing.ExecuteScalar() as string ?? throw new InvalidOperationException("The existing bar could not be resolved after deduplication.");
            }
        }
        if (!insertedBar && JournalHasBarImport(connection, transaction, journalId, barId)) return false;
        using var provenance = connection.CreateCommand();
        provenance.Transaction = transaction;
        provenance.CommandText = "INSERT OR IGNORE INTO bar_imports (import_batch_id, bar_id) VALUES ($batch, $bar)";
        provenance.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        provenance.Parameters.AddWithValue("$bar", barId);
        provenance.ExecuteNonQuery();
        return true;
    }

    private static void InsertDerivedTrade(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, PositionState state, string groupingPolicy, int sequence, string reviewKey, OrderLifecycleIndex orderLifecycles)
    {
        var tradeId = Guid.NewGuid().ToString("D");
        var closed = state.ClosedQuantity;
        var entryPrice = closed > 0 ? state.ClosedEntryCost / closed : state.EntryCost / Math.Max(1, state.OpenQuantity);
        var exitPrice = closed > 0 ? state.ExitCost / closed : (decimal?)null;
        var averagePoints = closed > 0 ? state.GrossPoints / closed : 0m;
        var status = state.OpenQuantity > 0 ? "open" : "closed";
        var note = string.Join(" ", state.Notes.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(3));
        var enrichment = EnrichTrade(state, entryPrice, exitPrice, Math.Max(state.MaxOpenQuantity, closed), orderLifecycles);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO trades (id, journal_id, import_batch_id, source_type, source_key, grouping_policy, sequence, symbol, account, direction, entry_utc, exit_utc, entry_price, exit_price, quantity, closed_quantity, gross_points, average_points, gross_pnl, exchange_fees, nfa_fees, clearing_fees, fees, net_pnl, mae_points, mfe_points, point_value, tick_size, initial_stop_price, initial_target_price, initial_risk_points, initial_risk_currency, r_multiple, exit_type, entry_order_price, exit_order_price, entry_chase_points, exit_chase_points, status, note, created_utc, instrument, review_key, source_timeframe) VALUES ($id, $journal, $batch, $source, $key, $grouping, $sequence, $symbol, $account, $direction, $entry, $exit, $entryPrice, $exitPrice, $quantity, $closed, $grossPoints, $averagePoints, $grossPnl, $exchangeFees, $nfaFees, $clearingFees, $fees, $netPnl, $mae, $mfe, $pointValue, $tickSize, $initialStop, $initialTarget, $initialRiskPoints, $initialRiskCurrency, $rMultiple, $exitType, $entryOrderPrice, $exitOrderPrice, $entryChasePoints, $exitChasePoints, $status, $note, $created, $instrument, $reviewKey, $sourceTimeframe)";
        command.Parameters.AddWithValue("$id", tradeId);
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$batch", state.ImportBatchId?.ToString("D") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$source", DerivedFillSource);
        command.Parameters.AddWithValue("$key", DerivedTradeSourceKey(state, sequence));
        command.Parameters.AddWithValue("$grouping", groupingPolicy);
        command.Parameters.AddWithValue("$sequence", sequence);
        command.Parameters.AddWithValue("$symbol", state.Symbol);
        command.Parameters.AddWithValue("$account", state.Account);
        command.Parameters.AddWithValue("$direction", state.Direction);
        command.Parameters.AddWithValue("$entry", state.EntryUtc.ToString("O", CultureInfo.InvariantCulture));
        AddNullable(command, "$exit", state.LastExitUtc);
        command.Parameters.AddWithValue("$entryPrice", NumberFormat.Decimal(entryPrice));
        AddNullable(command, "$exitPrice", exitPrice);
        command.Parameters.AddWithValue("$quantity", Math.Max(state.MaxOpenQuantity, closed));
        command.Parameters.AddWithValue("$closed", closed);
        command.Parameters.AddWithValue("$grossPoints", NumberFormat.Decimal(state.GrossPoints));
        command.Parameters.AddWithValue("$averagePoints", NumberFormat.Decimal(averagePoints));
        command.Parameters.AddWithValue("$grossPnl", NumberFormat.Decimal(state.GrossPnl));
        command.Parameters.AddWithValue("$exchangeFees", NumberFormat.Decimal(state.ExchangeFees));
        command.Parameters.AddWithValue("$nfaFees", NumberFormat.Decimal(state.NfaFees));
        command.Parameters.AddWithValue("$clearingFees", NumberFormat.Decimal(state.ClearingFees));
        command.Parameters.AddWithValue("$fees", NumberFormat.Decimal(state.Fees));
        command.Parameters.AddWithValue("$netPnl", NumberFormat.Decimal(state.GrossPnl - state.Fees));
        AddNullable(command, "$mae", state.MaePoints);
        AddNullable(command, "$mfe", state.MfePoints);
        command.Parameters.AddWithValue("$pointValue", NumberFormat.Decimal(enrichment.PointValue));
        command.Parameters.AddWithValue("$tickSize", NumberFormat.Decimal(enrichment.TickSize));
        AddNullable(command, "$initialStop", enrichment.InitialStopPrice);
        AddNullable(command, "$initialTarget", enrichment.InitialTargetPrice);
        AddNullable(command, "$initialRiskPoints", enrichment.InitialRiskPoints);
        AddNullable(command, "$initialRiskCurrency", enrichment.InitialRiskCurrency);
        AddNullable(command, "$rMultiple", enrichment.RMultiple);
        command.Parameters.AddWithValue("$exitType", enrichment.ExitType);
        AddNullable(command, "$entryOrderPrice", enrichment.EntryOrderPrice);
        AddNullable(command, "$exitOrderPrice", enrichment.ExitOrderPrice);
        AddNullable(command, "$entryChasePoints", enrichment.EntryChasePoints);
        AddNullable(command, "$exitChasePoints", enrichment.ExitChasePoints);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$note", note);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$instrument", state.Instrument);
        command.Parameters.AddWithValue("$reviewKey", reviewKey);
        command.Parameters.AddWithValue("$sourceTimeframe", state.SourceTimeframe);
        command.ExecuteNonQuery();

        foreach (var allocation in state.Allocations)
        {
            using var allocationCommand = connection.CreateCommand();
            allocationCommand.Transaction = transaction;
            allocationCommand.CommandText = "INSERT OR IGNORE INTO trade_fill_allocations (trade_id, fill_id, quantity) SELECT $trade, id, $quantity FROM fills WHERE journal_id = $journal AND source_type = $fillSource AND source_key = $key";
            allocationCommand.Parameters.AddWithValue("$trade", tradeId);
            allocationCommand.Parameters.AddWithValue("$quantity", allocation.Quantity);
            allocationCommand.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            allocationCommand.Parameters.AddWithValue("$fillSource", allocation.SourceType);
            allocationCommand.Parameters.AddWithValue("$key", allocation.SourceKey);
            allocationCommand.ExecuteNonQuery();
        }
    }

    private static string DerivedTradeSourceKey(PositionState state, int sequence) => $"{state.EntrySourceKey}:{sequence}";

    private static List<Fill> ReadFills(SqliteConnection connection, SqliteTransaction transaction, Guid journalId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {FillColumns} FROM fills WHERE journal_id = $journal ORDER BY account, symbol, event_utc, row_number, id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var fills = new List<Fill>();
        while (reader.Read())
        {
            fills.Add(new Fill
            {
                Id = Guid.Parse(reader.GetString(0)), JournalId = Guid.Parse(reader.GetString(1)), ImportBatchId = Guid.Parse(reader.GetString(2)), SourceType = reader.GetString(3), SourceKey = reader.GetString(4), ActivityType = reader.GetString(5), OrderActionSource = reader.GetString(6), EventUtc = ParseDate(reader.GetString(7)), TransactionUtc = reader.IsDBNull(8) ? null : ParseDate(reader.GetString(8)), SourceTimeText = reader.GetString(9), Symbol = reader.GetString(10), Account = reader.GetString(11), Side = reader.GetString(12), Quantity = reader.GetInt32(13), Price = ParseDecimal(reader.GetString(14)), Price2 = NullableDecimal(reader, 15), FilledQuantity = reader.IsDBNull(16) ? null : reader.GetInt32(16), OpenClose = reader.GetString(17), OrderType = reader.GetString(18), OrderStatus = reader.GetString(19), ParentOrderId = reader.GetString(20), High = NullableDecimal(reader, 21), Low = NullableDecimal(reader, 22), Note = reader.GetString(23), PositionQuantity = reader.IsDBNull(24) ? null : reader.GetInt32(24), OrderId = reader.GetString(25), ServiceOrderId = reader.GetString(26), ExchangeOrderId = reader.GetString(27), FillExecutionId = reader.GetString(28), ClientOrderId = reader.GetString(29), TimeInForce = reader.GetString(30), Username = reader.GetString(31), IsAutomated = NullableBool(reader, 32), AccountBalance = NullableDecimal(reader, 33), Fees = ParseDecimal(reader.GetString(34)), ExchangeFeePerContract = NullableDecimal(reader, 35), NfaFeePerContract = NullableDecimal(reader, 36), ClearingFeePerContract = NullableDecimal(reader, 37), RowNumber = reader.GetInt32(38), Instrument = string.IsNullOrWhiteSpace(reader.GetString(39)) ? InstrumentCatalog.ExtractRoot(reader.GetString(10)) : reader.GetString(39), PointValue = ParsePositiveOrFallback(reader, 40, InstrumentCatalog.Resolve(reader.GetString(10)).PointValue), TickSize = ParsePositiveOrFallback(reader, 41, InstrumentCatalog.Resolve(reader.GetString(10)).TickSize), SourceTimeframe = reader.GetString(42)
            });
        }
        return fills;
    }

    private static List<OrderEvent> ReadOrderEvents(SqliteConnection connection, SqliteTransaction transaction, Guid journalId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {OrderEventColumns} FROM order_events WHERE journal_id = $journal ORDER BY account, symbol, event_utc, row_number, id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var events = new List<OrderEvent>();
        while (reader.Read()) events.Add(ReadOrderEvent(reader));
        return events;
    }

    private static OrderEvent ReadOrderEvent(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)), JournalId = Guid.Parse(reader.GetString(1)), ImportBatchId = Guid.Parse(reader.GetString(2)), SourceType = reader.GetString(3), SourceKey = reader.GetString(4), OrderActionSource = reader.GetString(5), EventUtc = ParseDate(reader.GetString(6)), TransactionUtc = reader.IsDBNull(7) ? null : ParseDate(reader.GetString(7)), SourceTimeText = reader.GetString(8), Symbol = reader.GetString(9), Account = reader.GetString(10), InternalOrderId = reader.GetString(11), ServiceOrderId = reader.GetString(12), ParentOrderId = reader.GetString(13), ExchangeOrderId = reader.GetString(14), FillExecutionId = reader.GetString(15), OrderType = reader.GetString(16), OrderStatus = reader.GetString(17), Side = reader.GetString(18), OpenClose = reader.GetString(19), Price = NullableDecimal(reader, 20), Price2 = NullableDecimal(reader, 21), Quantity = reader.IsDBNull(22) ? null : reader.GetInt32(22), FilledQuantity = reader.IsDBNull(23) ? null : reader.GetInt32(23), FillPrice = NullableDecimal(reader, 24), PositionQuantity = reader.IsDBNull(25) ? null : reader.GetInt32(25), Note = reader.GetString(26), ClientOrderId = reader.GetString(27), TimeInForce = reader.GetString(28), Username = reader.GetString(29), IsAutomated = NullableBool(reader, 30), Fees = ParseDecimal(reader.GetString(31)), RowNumber = reader.GetInt32(32), Instrument = string.IsNullOrWhiteSpace(reader.GetString(33)) ? InstrumentCatalog.ExtractRoot(reader.GetString(9)) : reader.GetString(33)
    };

    private static AccountBalanceEvent ReadAccountBalanceEvent(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)), JournalId = Guid.Parse(reader.GetString(1)), ImportBatchId = Guid.Parse(reader.GetString(2)), SourceType = reader.GetString(3), SourceKey = reader.GetString(4), EventUtc = ParseDate(reader.GetString(5)), TransactionUtc = reader.IsDBNull(6) ? null : ParseDate(reader.GetString(6)), SourceTimeText = reader.GetString(7), Account = reader.GetString(8), Balance = NullableDecimal(reader, 9), Note = reader.GetString(10), RowNumber = reader.GetInt32(11)
    };

    private static AccountTransaction ReadAccountTransaction(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        JournalId = Guid.Parse(reader.GetString(1)),
        Type = ParseAccountTransactionType(reader.GetString(2)),
        EffectiveUtc = ParseDate(reader.GetString(3)),
        Amount = ParseDecimal(reader.GetString(4)),
        Note = reader.GetString(5),
        Revision = reader.GetInt32(6),
        CreatedUtc = ParseDate(reader.GetString(7)),
        UpdatedUtc = ParseDate(reader.GetString(8)),
        DeletedUtc = reader.IsDBNull(9) ? null : ParseDate(reader.GetString(9))
    };

    private static AccountTransaction? ReadAccountTransaction(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid transactionId, bool includeDeleted)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {AccountTransactionColumns} FROM account_transactions WHERE journal_id = $journal AND id = $id {(includeDeleted ? string.Empty : "AND deleted_utc IS NULL")}";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$id", transactionId.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadAccountTransaction(reader) : null;
    }

    private static AccountTransactionHistoryEntry ReadAccountTransactionHistory(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        JournalId = Guid.Parse(reader.GetString(1)),
        TransactionId = Guid.Parse(reader.GetString(2)),
        Revision = reader.GetInt32(3),
        Action = reader.GetString(4),
        BeforeJson = reader.GetString(5),
        AfterJson = reader.GetString(6),
        CreatedUtc = ParseDate(reader.GetString(7))
    };

    private static BrokerFeeProfile ReadBrokerFeeProfile(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        JournalId = Guid.Parse(reader.GetString(1)),
        Name = reader.GetString(2),
        Instrument = reader.GetString(3),
        Notes = reader.GetString(4),
        CommissionPerContractSide = NullableDecimal(reader, 5),
        ExchangePerContractSide = NullableDecimal(reader, 6),
        NfaPerContractSide = NullableDecimal(reader, 7),
        ClearingPerContractSide = NullableDecimal(reader, 8),
        PlatformMonthly = NullableDecimal(reader, 9),
        DataMonthly = NullableDecimal(reader, 10),
        OtherMonthly = NullableDecimal(reader, 11),
        Revision = reader.GetInt32(12),
        CreatedUtc = ParseDate(reader.GetString(13)),
        UpdatedUtc = ParseDate(reader.GetString(14))
    };

    private static BrokerFeeProfile? ReadBrokerFeeProfile(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid profileId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {BrokerFeeProfileColumns} FROM broker_fee_profiles WHERE journal_id = $journal AND id = $id";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$id", profileId.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBrokerFeeProfile(reader) : null;
    }

    private static void InsertBrokerFeeProfile(SqliteConnection connection, SqliteTransaction transaction, BrokerFeeProfile profile)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO broker_fee_profiles (id, journal_id, name, instrument, notes, commission_per_contract_side, exchange_per_contract_side, nfa_fee_per_contract_side, clearing_per_contract_side, platform_monthly, data_monthly, other_monthly, revision, created_utc, updated_utc) VALUES ($id, $journal, $name, $instrument, $notes, $commission, $exchange, $nfa, $clearing, $platform, $data, $other, $revision, $created, $updated)";
        command.Parameters.AddWithValue("$id", profile.Id.ToString("D"));
        command.Parameters.AddWithValue("$journal", profile.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$name", profile.Name);
        command.Parameters.AddWithValue("$instrument", profile.Instrument);
        command.Parameters.AddWithValue("$notes", profile.Notes);
        AddNullable(command, "$commission", profile.CommissionPerContractSide);
        AddNullable(command, "$exchange", profile.ExchangePerContractSide);
        AddNullable(command, "$nfa", profile.NfaPerContractSide);
        AddNullable(command, "$clearing", profile.ClearingPerContractSide);
        AddNullable(command, "$platform", profile.PlatformMonthly);
        AddNullable(command, "$data", profile.DataMonthly);
        AddNullable(command, "$other", profile.OtherMonthly);
        command.Parameters.AddWithValue("$revision", profile.Revision);
        command.Parameters.AddWithValue("$created", profile.CreatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updated", profile.UpdatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static void InsertBrokerFeeProfileHistory(SqliteConnection connection, SqliteTransaction transaction, BrokerFeeProfile profile, int revision, string action, string beforeJson, string afterJson, DateTimeOffset createdUtc)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO broker_fee_profile_history (id, journal_id, profile_id, revision, action, before_json, after_json, created_utc) VALUES ($id, $journal, $profile, $revision, $action, $before, $after, $created)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", profile.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$profile", profile.Id.ToString("D"));
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$before", string.IsNullOrWhiteSpace(beforeJson) ? "{}" : beforeJson);
        command.Parameters.AddWithValue("$after", string.IsNullOrWhiteSpace(afterJson) ? "{}" : afterJson);
        command.Parameters.AddWithValue("$created", createdUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static void EnsureBrokerFeeProfileNameAvailable(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string name, string instrument, Guid? excludedProfileId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM broker_fee_profiles WHERE journal_id = $journal AND lower(name) = lower($name) AND instrument = $instrument AND ($excluded IS NULL OR id <> $excluded))";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$instrument", instrument);
        command.Parameters.AddWithValue("$excluded", excludedProfileId?.ToString("D") ?? (object)DBNull.Value);
        if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
            throw new InvalidOperationException("A broker fee profile with this name already exists for the instrument.");
    }

    private static BrokerFeeProfileDraft NormalizeBrokerFeeProfileDraft(BrokerFeeProfileDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var name = TrimTo(draft.Name, 100);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A broker fee profile name is required.", nameof(draft));
        var rate = draft.ToRate();
        var values = new[]
        {
            rate.CommissionPerContractSide,
            rate.ExchangePerContractSide,
            rate.NfaPerContractSide,
            rate.ClearingPerContractSide,
            rate.PlatformMonthly,
            rate.DataMonthly,
            rate.OtherMonthly
        };
        if (values.Any(value => value.HasValue && value.Value < 0m))
            throw new ArgumentException("Broker fee values cannot be negative.", nameof(draft));
        if (!rate.HasInput)
            throw new ArgumentException("Enter at least one broker fee value.", nameof(draft));

        return new BrokerFeeProfileDraft
        {
            Name = name,
            Instrument = NormalizeBrokerFeeProfileInstrument(draft.Instrument),
            Notes = TrimTo(draft.Notes, 500),
            CommissionPerContractSide = draft.CommissionPerContractSide,
            ExchangePerContractSide = draft.ExchangePerContractSide,
            NfaPerContractSide = draft.NfaPerContractSide,
            ClearingPerContractSide = draft.ClearingPerContractSide,
            PlatformMonthly = draft.PlatformMonthly,
            DataMonthly = draft.DataMonthly,
            OtherMonthly = draft.OtherMonthly
        };
    }

    private static string NormalizeBrokerFeeProfileInstrument(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim() == BrokerFeeProfileDraft.AllInstruments)
            return BrokerFeeProfileDraft.AllInstruments;
        var instrument = InstrumentConfiguration.NormalizeCode(InstrumentCatalog.ExtractRoot(value));
        if (string.IsNullOrWhiteSpace(instrument)) throw new ArgumentException("The broker fee profile instrument is invalid.", nameof(value));
        if (instrument.Length > 32) throw new ArgumentException("The broker fee profile instrument is too long.", nameof(value));
        return instrument;
    }

    private static void InsertAccountTransaction(SqliteConnection connection, SqliteTransaction transaction, AccountTransaction entry)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO account_transactions (id, journal_id, transaction_type, effective_utc, amount, note, revision, created_utc, updated_utc, deleted_utc) VALUES ($id, $journal, $type, $effective, $amount, $note, $revision, $created, $updated, $deleted)";
        command.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
        command.Parameters.AddWithValue("$journal", entry.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$type", AccountTransactionTypeValue(entry.Type));
        command.Parameters.AddWithValue("$effective", entry.EffectiveUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$amount", NumberFormat.Decimal(entry.Amount));
        command.Parameters.AddWithValue("$note", entry.Note);
        command.Parameters.AddWithValue("$revision", entry.Revision);
        command.Parameters.AddWithValue("$created", entry.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updated", entry.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture));
        AddNullable(command, "$deleted", entry.DeletedUtc);
        command.ExecuteNonQuery();
    }

    private static void InsertAccountTransactionHistory(SqliteConnection connection, SqliteTransaction transaction, AccountTransaction entry, int revision, string action, string beforeJson, string afterJson, DateTimeOffset createdUtc)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO account_transaction_history (id, journal_id, transaction_id, revision, action, before_json, after_json, created_utc) VALUES ($id, $journal, $transaction, $revision, $action, $before, $after, $created)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", entry.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$transaction", entry.Id.ToString("D"));
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$before", beforeJson);
        command.Parameters.AddWithValue("$after", afterJson);
        command.Parameters.AddWithValue("$created", createdUtc.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static void ValidateAccountTransactionDraft(AccountTransactionDraft draft)
    {
        if (draft.Type is not AccountTransactionType.Deposit and not AccountTransactionType.Withdrawal and not AccountTransactionType.Correction)
            throw new ArgumentException("The account transaction type is invalid.", nameof(draft));
        if (draft.Type == AccountTransactionType.Correction)
        {
            if (draft.Amount == 0m)
                throw new ArgumentException("An account correction amount cannot be zero.", nameof(draft));
        }
        else if (draft.Amount <= 0m)
            throw new ArgumentException("Account transaction amount must be greater than zero.", nameof(draft));
        if (draft.EffectiveUtc == default)
            throw new ArgumentException("Account transaction time is required.", nameof(draft));
    }

    private static string AccountTransactionTypeValue(AccountTransactionType type) => type switch
    {
        AccountTransactionType.Deposit => "deposit",
        AccountTransactionType.Withdrawal => "withdrawal",
        AccountTransactionType.Correction => "correction",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static AccountTransactionType ParseAccountTransactionType(string value) => value.ToLowerInvariant() switch
    {
        "deposit" => AccountTransactionType.Deposit,
        "withdrawal" => AccountTransactionType.Withdrawal,
        "correction" => AccountTransactionType.Correction,
        _ => throw new FormatException($"Unknown account transaction type '{value}'.")
    };

    private static BenchmarkPoint ReadBenchmarkPoint(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)), JournalId = Guid.Parse(reader.GetString(1)), ImportBatchId = reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)), SeriesId = Guid.Parse(reader.GetString(3)), SourceType = reader.GetString(4), SourceKey = reader.GetString(5), Symbol = reader.GetString(6), Provider = reader.GetString(7), EventUtc = ParseDate(reader.GetString(8)), Value = ParseDecimal(reader.GetString(9)), SourceTimeText = reader.GetString(10), RowNumber = reader.GetInt32(11)
    };

    private static BenchmarkSeriesStatus ReadBenchmarkSeriesStatus(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        JournalId = Guid.Parse(reader.GetString(1)),
        Symbol = reader.GetString(2),
        Interval = reader.GetString(3),
        Provider = reader.GetString(4),
        SourceUrl = reader.GetString(5),
        CreatedUtc = ParseDate(reader.GetString(6)),
        LastFetchedUtc = reader.IsDBNull(7) ? null : ParseDate(reader.GetString(7)),
        LastAttemptedUtc = reader.IsDBNull(8) ? null : ParseDate(reader.GetString(8)),
        RequestedStart = NullableDateOnly(reader, 9),
        RequestedEnd = NullableDateOnly(reader, 10),
        LastError = reader.GetString(11),
        PointCount = Convert.ToInt32(reader.GetInt64(12), CultureInfo.InvariantCulture),
        FirstDate = NullableDateOnlyFromTimestamp(reader, 13),
        LastDate = NullableDateOnlyFromTimestamp(reader, 14)
    };

    private static OrderLifecycleIndex BuildOrderLifecycles(IReadOnlyList<OrderEvent> events)
    {
        var lifecycles = new List<OrderLifecycle>();
        foreach (var group in events
            .Where(x => !string.IsNullOrWhiteSpace(x.InternalOrderId))
            .GroupBy(x => $"{x.Account}\u001f{x.InternalOrderId}", StringComparer.OrdinalIgnoreCase))
        {
            var rows = group.OrderBy(x => x.EventUtc).ThenBy(x => x.RowNumber).ThenBy(x => x.Id).ToArray();
            var first = rows[0];
            var last = rows[^1];
            var filled = rows.Where(x => x.OrderStatus.Equals("Filled", StringComparison.OrdinalIgnoreCase)).LastOrDefault();
            var lifecycle = new OrderLifecycle
            {
                Account = first.Account,
                Symbol = first.Symbol,
                InternalOrderId = first.InternalOrderId,
                ParentOrderId = rows.Select(x => x.ParentOrderId).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? string.Empty,
                OrderType = first.OrderType,
                Side = first.Side,
                OpenClose = first.OpenClose,
                InitialPrice = rows.Select(x => x.Price).FirstOrDefault(x => x.HasValue),
                InitialPrice2 = rows.Select(x => x.Price2).FirstOrDefault(x => x.HasValue),
                SubmitUtc = first.EventUtc,
                LastUpdateUtc = last.EventUtc,
                FinalStatus = last.OrderStatus,
                FillPrice = filled?.FillPrice,
                FilledQuantity = filled?.FilledQuantity,
                FillExecutionId = filled?.FillExecutionId ?? rows.Select(x => x.FillExecutionId).LastOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? string.Empty,
                ExchangeOrderId = filled?.ExchangeOrderId ?? rows.Select(x => x.ExchangeOrderId).LastOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? string.Empty,
                ModifyCount = rows.Count(x => x.OrderStatus.Contains("modify", StringComparison.OrdinalIgnoreCase)),
                IsFilled = filled is not null,
                IsCanceled = last.OrderStatus.Equals("Canceled", StringComparison.OrdinalIgnoreCase),
                IsPartial = filled is null && rows.Any(x => x.OrderStatus.Contains("partial", StringComparison.OrdinalIgnoreCase))
            };
            lifecycles.Add(lifecycle);
        }

        var index = new OrderLifecycleIndex(lifecycles);
        return index;
    }

    private static TradeEnrichment EnrichTrade(PositionState state, decimal entryPrice, decimal? exitPrice, int quantity, OrderLifecycleIndex orderLifecycles)
    {
        var entryOrderReferences = state.EntryReferences
            .Select(reference => (Reference: reference, Order: orderLifecycles.Find(state.Account, reference.InternalOrderId, reference.ExchangeOrderId, reference.FillExecutionId)))
            .Where(x => x.Order?.InitialPrice.HasValue == true)
            .ToArray();
        var totalEntryOrderQuantity = entryOrderReferences.Sum(x => x.Reference.Quantity);
        var entryOrderPrice = totalEntryOrderQuantity > 0
            ? entryOrderReferences.Sum(x => x.Order!.InitialPrice!.Value * x.Reference.Quantity) / totalEntryOrderQuantity
            : (decimal?)null;

        OrderReference? lastExitReference = state.ExitReferences.Count > 0 ? state.ExitReferences[^1] : null;
        var lastExitOrder = lastExitReference is null
            ? null
            : orderLifecycles.Find(state.Account, lastExitReference.Value.InternalOrderId, lastExitReference.Value.ExchangeOrderId, lastExitReference.Value.FillExecutionId);
        var exitOrderPrice = lastExitOrder?.InitialPrice;

        var initialStop = FindProtectiveOrder(orderLifecycles, state, "stop");
        var initialTarget = FindProtectiveOrder(orderLifecycles, state, "target");
        var initialStopPrice = initialStop?.InitialPrice;
        var initialTargetPrice = initialTarget?.InitialPrice;
        var initialRiskPoints = initialStopPrice.HasValue ? Math.Abs(entryPrice - initialStopPrice.Value) : (decimal?)null;
        var initialRiskCurrency = initialRiskPoints.HasValue ? initialRiskPoints.Value * quantity * state.PointValue : (decimal?)null;
        var rMultiple = initialRiskCurrency is > 0m ? state.GrossPnl / initialRiskCurrency.Value : (decimal?)null;

        var entryChasePoints = entryOrderPrice.HasValue
            ? (state.Direction.Equals("Long", StringComparison.OrdinalIgnoreCase) ? entryPrice - entryOrderPrice.Value : entryOrderPrice.Value - entryPrice)
            : (decimal?)null;
        var exitChasePoints = exitOrderPrice.HasValue && exitPrice.HasValue
            ? (state.Direction.Equals("Long", StringComparison.OrdinalIgnoreCase) ? exitOrderPrice.Value - exitPrice.Value : exitPrice.Value - exitOrderPrice.Value)
            : (decimal?)null;

        var exitType = state.LastExitType;
        if (string.IsNullOrWhiteSpace(exitType) && lastExitOrder is not null)
            exitType = ClassifyExitType(lastExitOrder.OrderType);

        return new TradeEnrichment(
            state.PointValue,
            state.TickSize,
            initialStopPrice,
            initialTargetPrice,
            initialRiskPoints,
            initialRiskCurrency,
            rMultiple,
            exitType,
            entryOrderPrice,
            exitOrderPrice,
            entryChasePoints,
            exitChasePoints);
    }

    private static OrderLifecycle? FindProtectiveOrder(OrderLifecycleIndex orderLifecycles, PositionState state, string kind)
    {
        var entryOrderIds = state.EntryReferences
            .Select(x => x.InternalOrderId)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return orderLifecycles.All
            .Where(x => x.Account.Equals(state.Account, StringComparison.OrdinalIgnoreCase)
                && entryOrderIds.Contains(x.ParentOrderId)
                && x.InitialPrice.HasValue
                && (kind.Equals("stop", StringComparison.OrdinalIgnoreCase)
                    ? x.OrderType.Contains("stop", StringComparison.OrdinalIgnoreCase)
                    : x.OrderType.Contains("limit", StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(x.OpenClose) || x.OpenClose.Equals("Close", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(x => x.SubmitUtc)
            .ThenBy(x => x.InternalOrderId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static string ClassifyExitType(string orderType)
    {
        if (orderType.Contains("stop", StringComparison.OrdinalIgnoreCase)) return "stop";
        if (orderType.Contains("limit", StringComparison.OrdinalIgnoreCase)) return "target";
        return "manual";
    }

    public ImportBatch? GetImport(Guid importId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ImportColumns} FROM import_batches WHERE id = $id";
        command.Parameters.AddWithValue("$id", importId.ToString("D"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadImport(reader) : null;
    }

    private static IEnumerable<string> GetFillSymbols(SqliteConnection connection, Guid journalId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT symbol FROM fills WHERE journal_id = $journal";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return reader.GetString(0);
    }

    private static decimal? ReadFirstAccountBalance(SqliteConnection connection, Guid journalId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT balance FROM account_balance_events WHERE journal_id = $journal AND balance IS NOT NULL ORDER BY event_utc, row_number, id LIMIT 1";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : ParseDecimal(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
    }

    /// <summary>
    /// Databases created before correction entries carry a CHECK constraint that only allows deposits and
    /// withdrawals. SQLite cannot alter a CHECK in place, so rebuild the table (rows, ids, and history kept).
    /// </summary>
    private static void AllowAccountCorrectionType(SqliteConnection connection)
    {
        using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'account_transactions'";
            if (query.ExecuteScalar() is not string sql || sql.Contains("'correction'", StringComparison.OrdinalIgnoreCase)) return;
        }

        void Execute(string text, SqliteTransaction? transaction = null)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = text;
            command.ExecuteNonQuery();
        }

        // Foreign keys must be off outside a transaction so account_transaction_history survives the swap.
        Execute("PRAGMA foreign_keys = OFF");
        try
        {
            using var transaction = connection.BeginTransaction();
            Execute("CREATE TABLE account_transactions_rebuild (id TEXT PRIMARY KEY, journal_id TEXT NOT NULL REFERENCES journals(id) ON DELETE CASCADE, transaction_type TEXT NOT NULL CHECK(transaction_type IN ('deposit', 'withdrawal', 'correction')), effective_utc TEXT NOT NULL, amount TEXT NOT NULL, note TEXT NOT NULL DEFAULT '', revision INTEGER NOT NULL DEFAULT 1, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, deleted_utc TEXT NULL)", transaction);
            Execute("INSERT INTO account_transactions_rebuild (id, journal_id, transaction_type, effective_utc, amount, note, revision, created_utc, updated_utc, deleted_utc) SELECT id, journal_id, transaction_type, effective_utc, amount, note, revision, created_utc, updated_utc, deleted_utc FROM account_transactions", transaction);
            Execute("DROP TABLE account_transactions", transaction);
            Execute("ALTER TABLE account_transactions_rebuild RENAME TO account_transactions", transaction);
            Execute("CREATE INDEX IF NOT EXISTS ix_account_transactions_journal_time ON account_transactions(journal_id, effective_utc, created_utc, id)", transaction);
            using (var check = connection.CreateCommand())
            {
                check.Transaction = transaction;
                check.CommandText = "PRAGMA foreign_key_check";
                using var reader = check.ExecuteReader();
                if (reader.Read()) throw new InvalidOperationException("Account transaction migration left a broken foreign key.");
            }
            transaction.Commit();
        }
        finally
        {
            Execute("PRAGMA foreign_keys = ON");
        }
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        var exists = false;
        using (var query = connection.CreateCommand())
        {
            query.CommandText = $"PRAGMA table_info([{table}])";
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }
        if (exists) return;

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE [{table}] ADD COLUMN [{column}] {definition}";
        alter.ExecuteNonQuery();
    }

    private static void BackfillDailyJournalSearchText(SqliteConnection connection)
    {
        var rows = new List<(string Id, string State)>();
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT id, editor_state_json FROM daily_review_journals WHERE search_text IS NULL";
            using var reader = read.ExecuteReader();
            while (reader.Read()) rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        if (rows.Count == 0) return;
        using var transaction = connection.BeginTransaction();
        foreach (var row in rows)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE daily_review_journals SET search_text = $searchText WHERE id = $id AND search_text IS NULL";
            update.Parameters.AddWithValue("$searchText", LexicalPlainText.Extract(row.State));
            update.Parameters.AddWithValue("$id", row.Id);
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void BackfillTradeReviewKeys(SqliteConnection connection)
    {
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT id, journal_id, source_type, source_key, grouping_policy, account, symbol, direction FROM trades WHERE review_key = '' OR review_key IS NULL";
        var rows = new List<(string Id, Guid JournalId, string SourceType, string SourceKey, string Grouping, string Account, string Symbol, string Direction)>();
        using (var reader = read.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((
                    reader.GetString(0),
                    Guid.Parse(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7)));
            }
        }

        foreach (var row in rows)
        {
            var anchor = row.SourceKey;
            if (row.SourceType.Equals(DerivedFillSource, StringComparison.OrdinalIgnoreCase))
            {
                var separator = anchor.LastIndexOf(':');
                if (separator > 0 && int.TryParse(anchor[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    anchor = anchor[..separator];
            }
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE trades SET review_key = $reviewKey WHERE id = $id";
            update.Parameters.AddWithValue("$reviewKey", CreateTradeReviewKey(row.JournalId, row.SourceType, anchor, row.Grouping, row.Account, row.Symbol, row.Direction));
            update.Parameters.AddWithValue("$id", row.Id);
            update.ExecuteNonQuery();
        }
    }

    public static string CreateTradeReviewKey(Guid journalId, string sourceType, string sourceAnchor, string groupingPolicy, string account, string symbol, string direction)
    {
        static string Fold(string value) => value.Trim().ToUpperInvariant();
        var canonical = sourceType.Equals(DerivedFillSource, StringComparison.OrdinalIgnoreCase)
            ? string.Join('\u001f', "v1", "derived", journalId.ToString("D"), Fold(sourceType), sourceAnchor.Trim(), Fold(groupingPolicy), Fold(account), Fold(symbol), Fold(direction))
            : string.Join('\u001f', "v1", "direct", journalId.ToString("D"), Fold(sourceType), sourceAnchor.Trim());
        return "tfrk_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static McpAccessToken ReadMcpAccessToken(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        Name = reader.GetString(1),
        TokenPrefix = reader.GetString(2),
        Scopes = reader.GetString(3),
        CreatedUtc = ParseDate(reader.GetString(4)),
        LastUsedUtc = reader.IsDBNull(5) ? null : ParseDate(reader.GetString(5)),
        RevokedUtc = reader.IsDBNull(6) ? null : ParseDate(reader.GetString(6))
    };

    private static IReadOnlyList<Guid> ReadMcpTokenJournalIds(SqliteConnection connection, Guid tokenId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT journal_id FROM mcp_token_journals WHERE token_id = $token ORDER BY journal_id";
        command.Parameters.AddWithValue("$token", tokenId.ToString("D"));
        var ids = new List<Guid>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(Guid.Parse(reader.GetString(0)));
        return ids;
    }

    private static McpAccessToken WithJournalIds(McpAccessToken token, IReadOnlyList<Guid> journalIds) => new()
    {
        Id = token.Id,
        Name = token.Name,
        TokenPrefix = token.TokenPrefix,
        Scopes = token.Scopes,
        CreatedUtc = token.CreatedUtc,
        LastUsedUtc = token.LastUsedUtc,
        RevokedUtc = token.RevokedUtc,
        JournalIds = journalIds
    };

    private static Journal ReadJournal(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)), Name = reader.GetString(1), ExecutionContext = reader.GetString(2), Labels = reader.GetString(3), DescriptionLexicalStateJson = reader.GetString(4), TimeZone = reader.GetString(5), Currency = reader.GetString(6), GroupingPolicy = reader.GetString(7), StartingEquity = NullableDecimal(reader, 8), ImportWatchDirectory = reader.GetString(9), CreatedUtc = ParseDate(reader.GetString(10)), ImportWatchFile = reader.GetString(11), ImportWatchFileEnabled = reader.GetInt64(12) != 0
    };

    private static string InferSourceApplication(string sourceApplication, string sourceType)
    {
        if (!string.IsNullOrWhiteSpace(sourceApplication)) return sourceApplication;
        return sourceType switch
        {
            TradeFoundryConstants.SierraFills => TradeFoundryConstants.SierraChart,
            TradeFoundryConstants.TradingViewAccount or TradeFoundryConstants.TradingViewStrategy => TradeFoundryConstants.TradingView,
            TradeFoundryConstants.NinjaTraderTrades => TradeFoundryConstants.NinjaTrader,
            TradeFoundryConstants.BenchmarkSeries => TradeFoundryConstants.Benchmark,
            TradeFoundryConstants.OhlcvBars => TradeFoundryConstants.Ohlcv,
            TradeFoundryConstants.SierraOhlcBars => TradeFoundryConstants.SierraChart,
            _ => string.Empty
        };
    }

    private static ImportBatch ReadImport(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)), JournalId = Guid.Parse(reader.GetString(1)), FileName = reader.GetString(2), SourceApplication = InferSourceApplication(reader.IsDBNull(3) ? string.Empty : reader.GetString(3), reader.GetString(4)), SourceType = reader.GetString(4), ImportedUtc = ParseDate(reader.GetString(5)), TotalRows = reader.GetInt32(6), NewRows = reader.GetInt32(7), DuplicateRows = reader.GetInt32(8), Status = reader.GetString(9), Message = reader.GetString(10)
    };

    private static List<TradeReviewAnnotation> ReadTradeReviews(SqliteConnection connection, SqliteTransaction? transaction, Guid journalId)
    {
        var tags = ReadReviewTags(connection, transaction, journalId);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {TradeReviewColumns} FROM trade_review_annotations WHERE journal_id = $journal";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        using var reader = command.ExecuteReader();
        var reviews = new List<TradeReviewAnnotation>();
        while (reader.Read()) reviews.Add(ReadTradeReview(reader, tags));
        return reviews;
    }

    private static TradeReviewAnnotation ReadTradeReview(SqliteDataReader reader, IReadOnlyDictionary<string, IReadOnlyList<Tag>> tagsByKey)
    {
        // tags_json is only a copy of the names at the last save. The links are the truth.
        var tags = tagsByKey.GetValueOrDefault(reader.GetString(2)) ?? Array.Empty<Tag>();
        return new TradeReviewAnnotation
        {
            JournalId = Guid.Parse(reader.GetString(1)),
            ReviewKey = reader.GetString(2),
            Revision = reader.GetInt32(3),
            ReviewNote = reader.GetString(4),
            Setup = reader.GetString(5),
            Tags = tags.Select(tag => tag.Name).ToArray(),
            TagIds = tags.Select(tag => tag.Id).ToArray(),
            PlannedEntryPrice = NullableDecimal(reader, 7),
            PlannedStopPrice = NullableDecimal(reader, 8),
            PlannedTargetPrice = NullableDecimal(reader, 9),
            PlannedRiskPoints = NullableDecimal(reader, 10),
            PlannedRiskCurrency = NullableDecimal(reader, 11),
            ExchangeFees = NullableDecimal(reader, 12),
            NfaFees = NullableDecimal(reader, 13),
            ClearingFees = NullableDecimal(reader, 14),
            AllInCommission = NullableDecimal(reader, 15),
            PlanAdherence = reader.GetString(16),
            ProcessRating = reader.IsDBNull(17) ? null : reader.GetInt32(17),
            Mistakes = reader.GetString(18),
            Lessons = reader.GetString(19),
            UpdatedUtc = ParseDate(reader.GetString(20)),
            EmotionalState = reader.GetString(21),
            EntryGrade = reader.GetString(22),
            ManagementGrade = reader.GetString(23),
            ExitGrade = reader.GetString(24)
        };
    }

    private static TradeReviewHistoryEntry ReadTradeReviewHistory(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        JournalId = Guid.Parse(reader.GetString(1)),
        ReviewKey = reader.GetString(2),
        Revision = reader.GetInt32(3),
        Action = reader.GetString(4),
        BeforeJson = reader.GetString(5),
        AfterJson = reader.GetString(6),
        Reason = reader.GetString(7),
        CreatedUtc = ParseDate(reader.GetString(8))
    };

    private static TradeReviewAttachment ReadTradeReviewAttachment(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        JournalId = Guid.Parse(reader.GetString(1)),
        ReviewKey = reader.GetString(2),
        StorageKey = reader.GetString(3),
        OriginalFileName = reader.GetString(4),
        Caption = reader.GetString(5),
        ContentType = reader.GetString(6),
        Length = reader.GetInt64(7),
        CreatedUtc = ParseDate(reader.GetString(8))
    };

    private static DailyJournalImage ReadDailyJournalImage(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        JournalId = Guid.Parse(reader.GetString(1)),
        Date = DateOnly.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
        StorageKey = reader.GetString(3),
        OriginalFileName = reader.GetString(4),
        ContentType = reader.GetString(5),
        Length = reader.GetInt64(6),
        CreatedUtc = ParseDate(reader.GetString(7))
    };

    private static DailyJournalEntry ReadDailyJournal(SqliteDataReader reader) => new()
    {
        JournalId = Guid.Parse(reader.GetString(1)),
        Date = DateOnly.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
        Revision = reader.GetInt32(3),
        Text = reader.GetString(4),
        UpdatedUtc = reader.IsDBNull(6) ? null : ParseDate(reader.GetString(6))
    };

    private static DailyJournalEntry ReadDailyJournalOrDefault(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, DateOnly date)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, journal_id, review_date, revision, editor_state_json, search_text, updated_utc FROM daily_review_journals WHERE journal_id = $journal AND review_date = $date";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? ReadDailyJournal(reader)
            : new DailyJournalEntry { JournalId = journalId, Date = date };
    }

    private static void InsertDailyJournalHistory(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, DateOnly date, int revision, string action, string beforeJson, string afterJson, string reason, DateTimeOffset createdUtc)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO daily_review_journal_history (id, journal_id, review_date, revision, action, before_json, after_json, reason, created_utc) VALUES ($id, $journal, $date, $revision, $action, $before, $after, $reason, $created)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$before", beforeJson);
        command.Parameters.AddWithValue("$after", afterJson);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$created", createdUtc.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static TradeReviewAnnotation EmptyTradeReview(Guid journalId, string reviewKey, int revision = 0) => new()
    {
        JournalId = journalId,
        ReviewKey = reviewKey,
        Revision = revision
    };

    private static string NormalizeReviewNote(string? note)
    {
        var value = note?.Trim() ?? string.Empty;
        if (value.Length > 64000) throw new ArgumentException("Review notes cannot exceed 64,000 characters.");
        return string.IsNullOrWhiteSpace(LexicalPlainText.Extract(value)) ? string.Empty : value;
    }

    private static TradeReviewPatch NormalizeReviewPatch(TradeReviewPatch patch) => new()
    {
        ReviewNote = NormalizeReviewNote(patch.ReviewNote),
        Setup = TrimTo(patch.Setup, 240),
        TagIds = patch.TagIds,
        PlannedEntryPrice = patch.PlannedEntryPrice,
        PlannedStopPrice = patch.PlannedStopPrice,
        PlannedTargetPrice = patch.PlannedTargetPrice,
        PlannedRiskPoints = patch.PlannedRiskPoints,
        PlannedRiskCurrency = patch.PlannedRiskCurrency,
        ExchangeFees = patch.ExchangeFees,
        NfaFees = patch.NfaFees,
        ClearingFees = patch.ClearingFees,
        AllInCommission = patch.AllInCommission,
        PlanAdherence = TrimTo(patch.PlanAdherence, 32).ToLowerInvariant(),
        ProcessRating = patch.ProcessRating,
        EmotionalState = NormalizeChoice(patch.EmotionalState, upper: false),
        EntryGrade = NormalizeChoice(patch.EntryGrade, upper: true),
        ManagementGrade = NormalizeChoice(patch.ManagementGrade, upper: true),
        ExitGrade = NormalizeChoice(patch.ExitGrade, upper: true),
        Mistakes = TrimTo(patch.Mistakes, 2000),
        Lessons = TrimTo(patch.Lessons, 2000),
        Reason = TrimTo(patch.Reason, 500),
        ExpectedRevision = patch.ExpectedRevision
    };

    private static TradeReviewAnnotation AnnotationFromPatch(Guid journalId, string reviewKey, int revision, TradeReviewPatch patch, IReadOnlyList<Tag> tags, DateTimeOffset updatedUtc) => new()
    {
        JournalId = journalId,
        ReviewKey = reviewKey,
        Revision = revision,
        ReviewNote = patch.ReviewNote,
        Setup = patch.Setup,
        Tags = tags.Select(tag => tag.Name).ToArray(),
        TagIds = tags.Select(tag => tag.Id).ToArray(),
        PlannedEntryPrice = patch.PlannedEntryPrice,
        PlannedStopPrice = patch.PlannedStopPrice,
        PlannedTargetPrice = patch.PlannedTargetPrice,
        PlannedRiskPoints = patch.PlannedRiskPoints,
        PlannedRiskCurrency = patch.PlannedRiskCurrency,
        ExchangeFees = patch.ExchangeFees,
        NfaFees = patch.NfaFees,
        ClearingFees = patch.ClearingFees,
        AllInCommission = patch.AllInCommission,
        PlanAdherence = patch.PlanAdherence,
        ProcessRating = patch.ProcessRating,
        EmotionalState = patch.EmotionalState,
        EntryGrade = patch.EntryGrade,
        ManagementGrade = patch.ManagementGrade,
        ExitGrade = patch.ExitGrade,
        Mistakes = patch.Mistakes,
        Lessons = patch.Lessons,
        UpdatedUtc = updatedUtc
    };

    private static TradeReviewPatch PatchFromAnnotation(TradeReviewAnnotation annotation, int expectedRevision, string reason) => new()
    {
        ReviewNote = annotation.ReviewNote,
        Setup = annotation.Setup,
        PlannedEntryPrice = annotation.PlannedEntryPrice,
        PlannedStopPrice = annotation.PlannedStopPrice,
        PlannedTargetPrice = annotation.PlannedTargetPrice,
        PlannedRiskPoints = annotation.PlannedRiskPoints,
        PlannedRiskCurrency = annotation.PlannedRiskCurrency,
        ExchangeFees = annotation.ExchangeFees,
        NfaFees = annotation.NfaFees,
        ClearingFees = annotation.ClearingFees,
        AllInCommission = annotation.AllInCommission,
        PlanAdherence = annotation.PlanAdherence,
        ProcessRating = annotation.ProcessRating,
        EmotionalState = annotation.EmotionalState,
        EntryGrade = annotation.EntryGrade,
        ManagementGrade = annotation.ManagementGrade,
        ExitGrade = annotation.ExitGrade,
        Mistakes = annotation.Mistakes,
        Lessons = annotation.Lessons,
        Reason = reason,
        ExpectedRevision = expectedRevision
    };

    /// <summary>A review choice as stored: trimmed, and lower case for states or upper case for grades.</summary>
    private static string NormalizeChoice(string? value, bool upper)
    {
        var trimmed = TrimTo(value, 32);
        return upper ? trimmed.ToUpperInvariant() : trimmed.ToLowerInvariant();
    }

    private static string TrimTo(string? value, int maxLength)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string[] SearchTerms(string? query) => (query ?? string.Empty)
        .Trim()
        .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(term => term.Length > 80 ? term[..80] : term)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(8)
        .ToArray();

    private static void AddPaletteSearchTerms(List<string> filters, SqliteCommand command, string expression, IReadOnlyList<string> terms)
    {
        for (var index = 0; index < terms.Count; index++)
        {
            var parameter = $"$paletteTerm{index}";
            filters.Add($"({expression}) LIKE {parameter} ESCAPE '\\'");
            command.Parameters.AddWithValue(parameter, $"%{EscapeLike(terms[index])}%");
        }
    }

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static string StringOrEmpty(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);

    private static string SerializeReview(TradeReviewAnnotation annotation) => JsonSerializer.Serialize(annotation);

    private static TradeReviewAnnotation ReadTradeReviewOrHistoryRevision(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string reviewKey)
    {
        var tags = ReadReviewTags(connection, transaction, journalId, reviewKey);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"SELECT {TradeReviewColumns} FROM trade_review_annotations WHERE journal_id = $journal AND review_key = $reviewKey";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            command.Parameters.AddWithValue("$reviewKey", reviewKey);
            using var reader = command.ExecuteReader();
            if (reader.Read()) return ReadTradeReview(reader, tags);
        }

        using var history = connection.CreateCommand();
        history.Transaction = transaction;
        history.CommandText = "SELECT MAX(revision) FROM trade_review_history WHERE journal_id = $journal AND review_key = $reviewKey";
        history.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        history.Parameters.AddWithValue("$reviewKey", reviewKey);
        var value = history.ExecuteScalar();
        return value is null or DBNull ? EmptyTradeReview(journalId, reviewKey) : EmptyTradeReview(journalId, reviewKey, Convert.ToInt32(value, CultureInfo.InvariantCulture));
    }

    private static void InsertTradeReviewHistory(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string reviewKey, int revision, string action, string beforeJson, string afterJson, string reason, DateTimeOffset createdUtc)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO trade_review_history (id, journal_id, review_key, revision, action, before_json, after_json, reason, created_utc) VALUES ($id, $journal, $reviewKey, $revision, $action, $before, $after, $reason, $created)";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$reviewKey", reviewKey);
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$before", string.IsNullOrWhiteSpace(beforeJson) ? "{}" : beforeJson);
        command.Parameters.AddWithValue("$after", string.IsNullOrWhiteSpace(afterJson) ? "{}" : afterJson);
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$created", createdUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static IReadOnlyList<string> ReadReviewKeysForImport(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, Guid batchId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT DISTINCT review_key FROM trades WHERE journal_id = $journal AND review_key <> '' AND (import_batch_id = $batch OR EXISTS (SELECT 1 FROM trade_fill_allocations a JOIN fills f ON f.id = a.fill_id WHERE a.trade_id = trades.id AND f.import_batch_id = $batch))";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$batch", batchId.ToString("D"));
        using var reader = command.ExecuteReader();
        var keys = new List<string>();
        while (reader.Read()) keys.Add(reader.GetString(0));
        return keys;
    }

    private static void RemoveTradeReviewForSource(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, string reviewKey)
    {
        var current = ReadTradeReviewOrHistoryRevision(connection, transaction, journalId, reviewKey);
        InsertTradeReviewHistory(connection, transaction, journalId, reviewKey, current.Revision + 1, "source_removed", SerializeReview(current), "{}", "Source import was undone; review annotations were removed.", DateTimeOffset.UtcNow);

        TagExecute(connection, transaction, "DELETE FROM trade_review_tags WHERE journal_id = $journal AND review_key = $key", ("$journal", journalId), ("$key", reviewKey));
        using (var annotation = connection.CreateCommand())
        {
            annotation.Transaction = transaction;
            annotation.CommandText = "DELETE FROM trade_review_annotations WHERE journal_id = $journal AND review_key = $reviewKey";
            annotation.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            annotation.Parameters.AddWithValue("$reviewKey", reviewKey);
            annotation.ExecuteNonQuery();
        }

        using var attachments = connection.CreateCommand();
        attachments.Transaction = transaction;
        attachments.CommandText = "UPDATE trade_review_attachments SET removed_utc = $removed WHERE journal_id = $journal AND review_key = $reviewKey AND removed_utc IS NULL";
        attachments.Parameters.AddWithValue("$removed", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        attachments.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        attachments.Parameters.AddWithValue("$reviewKey", reviewKey);
        attachments.ExecuteNonQuery();
    }

    private static Trade ReadTrade(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)), JournalId = Guid.Parse(reader.GetString(1)), ImportBatchId = reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)), SourceType = reader.GetString(3), SourceKey = reader.GetString(4), GroupingPolicy = reader.GetString(5), Sequence = reader.GetInt32(6), Symbol = reader.GetString(7), Account = reader.GetString(8), Direction = reader.GetString(9), EntryUtc = ParseDate(reader.GetString(10)), ExitUtc = reader.IsDBNull(11) ? null : ParseDate(reader.GetString(11)), EntryPrice = ParseDecimal(reader.GetString(12)), ExitPrice = reader.IsDBNull(13) ? null : ParseDecimal(reader.GetString(13)), Quantity = reader.GetInt32(14), ClosedQuantity = reader.GetInt32(15), GrossPoints = ParseDecimal(reader.GetString(16)), AveragePoints = ParseDecimal(reader.GetString(17)), GrossPnl = ParseDecimal(reader.GetString(18)), ExchangeFees = ParseDecimal(reader.GetString(19)), NfaFees = ParseDecimal(reader.GetString(20)), ClearingFees = ParseDecimal(reader.GetString(21)), Fees = ParseDecimal(reader.GetString(22)), NetPnl = ParseDecimal(reader.GetString(23)), MaePoints = reader.IsDBNull(24) ? null : ParseDecimal(reader.GetString(24)), MfePoints = reader.IsDBNull(25) ? null : ParseDecimal(reader.GetString(25)), PointValue = ParseDecimal(reader.GetString(26)), TickSize = ParseDecimal(reader.GetString(27)), InitialStopPrice = NullableDecimal(reader, 28), InitialTargetPrice = NullableDecimal(reader, 29), InitialRiskPoints = NullableDecimal(reader, 30), InitialRiskCurrency = NullableDecimal(reader, 31), RMultiple = NullableDecimal(reader, 32), ExitType = reader.GetString(33), EntryOrderPrice = NullableDecimal(reader, 34), ExitOrderPrice = NullableDecimal(reader, 35), EntryChasePoints = NullableDecimal(reader, 36), ExitChasePoints = NullableDecimal(reader, 37), Status = reader.GetString(38), Note = reader.GetString(39), Instrument = string.IsNullOrWhiteSpace(reader.GetString(40)) ? InstrumentCatalog.ExtractRoot(reader.GetString(7)) : reader.GetString(40), ReviewKey = reader.GetString(41), HasReviewNotes = Convert.ToInt32(reader.GetValue(42), CultureInfo.InvariantCulture) != 0, HasReviewImages = Convert.ToInt32(reader.GetValue(43), CultureInfo.InvariantCulture) != 0, SourceTimeframe = reader.GetString(44),
        Strategy = reader.GetString(45), EntryName = reader.GetString(46), ExitName = reader.GetString(47)
    };

    private static PersistedMarketDayFeature ReadMarketDayFeature(SqliteDataReader reader) => new()
    {
        FeatureVersion = reader.GetString(0),
        SourceInterval = reader.GetString(1),
        Symbol = reader.GetString(2),
        TradeDate = DateOnly.ParseExact(reader.GetString(3), "yyyy-MM-dd", CultureInfo.InvariantCulture),
        Open = ParseDecimal(reader.GetString(4)),
        High = ParseDecimal(reader.GetString(5)),
        Low = ParseDecimal(reader.GetString(6)),
        Close = ParseDecimal(reader.GetString(7)),
        RthRangePoints = ParseDecimal(reader.GetString(8)),
        Atr20 = NullableDecimal(reader, 9),
        NormalizedRange = NullableDecimal(reader, 10),
        OpenToClosePoints = ParseDecimal(reader.GetString(11)),
        DirectionalEfficiency = ParseDecimal(reader.GetString(12)),
        PathEfficiency = ParseDecimal(reader.GetString(13)),
        CloseLocation = NullableDecimal(reader, 14),
        VwapCrossings = reader.GetInt32(15),
        PercentSessionAboveVwap = NullableDecimal(reader, 16),
        PercentSessionBelowVwap = NullableDecimal(reader, 17),
        PercentHigherHighs = NullableDecimal(reader, 18),
        PercentHigherLows = NullableDecimal(reader, 19),
        PercentLowerHighs = NullableDecimal(reader, 20),
        PercentLowerLows = NullableDecimal(reader, 21),
        MaximumFavorableDirectionalExcursion = NullableDecimal(reader, 22),
        MaximumCountertrendExcursion = NullableDecimal(reader, 23),
        OvernightHigh = NullableDecimal(reader, 24),
        OvernightLow = NullableDecimal(reader, 25),
        OvernightRange = NullableDecimal(reader, 26),
        OvernightDirection = reader.GetString(27),
        GapFromPriorRthClose = NullableDecimal(reader, 28),
        GapDirection = reader.GetString(29),
        VolatilityMeasurePoints = NullableDecimal(reader, 30),
        Direction = reader.GetString(31),
        RthBarCount = reader.GetInt32(32),
        OvernightBarCount = reader.GetInt32(33)
    };

    private static Bar ReadBar(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)), SeriesId = Guid.Parse(reader.GetString(1)), Symbol = reader.GetString(2), Interval = reader.GetString(3), EventUtc = ParseDate(reader.GetString(4)), Open = ParseDecimal(reader.GetString(5)), High = ParseDecimal(reader.GetString(6)), Low = ParseDecimal(reader.GetString(7)), Close = ParseDecimal(reader.GetString(8)), Volume = reader.IsDBNull(9) ? null : reader.GetInt64(9), NumberOfTrades = reader.IsDBNull(10) ? null : reader.GetInt64(10), BidVolume = reader.IsDBNull(11) ? null : reader.GetInt64(11), AskVolume = reader.IsDBNull(12) ? null : reader.GetInt64(12)
    };

    private static Fill ScaleFill(Fill fill, int quantity)
    {
        var fee = fill.Quantity == 0 ? 0m : fill.Fees * quantity / fill.Quantity;
        return new Fill
        {
            Id = fill.Id, JournalId = fill.JournalId, ImportBatchId = fill.ImportBatchId, SourceType = fill.SourceType, SourceKey = fill.SourceKey,
            ActivityType = fill.ActivityType, OrderActionSource = fill.OrderActionSource, EventUtc = fill.EventUtc, TransactionUtc = fill.TransactionUtc, SourceTimeText = fill.SourceTimeText, SourceTimeframe = fill.SourceTimeframe, Symbol = fill.Symbol, Account = fill.Account, Side = fill.Side,
            Quantity = quantity, Price = fill.Price, Price2 = fill.Price2, FilledQuantity = fill.FilledQuantity, OpenClose = fill.OpenClose, OrderType = fill.OrderType, OrderStatus = fill.OrderStatus, ParentOrderId = fill.ParentOrderId, High = fill.High, Low = fill.Low, Note = fill.Note,
            PositionQuantity = fill.PositionQuantity, OrderId = fill.OrderId, ServiceOrderId = fill.ServiceOrderId, ExchangeOrderId = fill.ExchangeOrderId, FillExecutionId = fill.FillExecutionId, ClientOrderId = fill.ClientOrderId, TimeInForce = fill.TimeInForce, Username = fill.Username, IsAutomated = fill.IsAutomated, AccountBalance = fill.AccountBalance, Fees = fee, ExchangeFeePerContract = fill.ExchangeFeePerContract, NfaFeePerContract = fill.NfaFeePerContract, ClearingFeePerContract = fill.ClearingFeePerContract, RowNumber = fill.RowNumber, Instrument = fill.Instrument, PointValue = fill.PointValue, TickSize = fill.TickSize
        };
    }

    private static void AddNullable(SqliteCommand command, string name, object? value)
    {
        var converted = value switch
        {
            null => DBNull.Value,
            DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
            decimal number => NumberFormat.Decimal(number),
            _ => value
        };
        command.Parameters.AddWithValue(name, converted);
    }
    private static decimal ParseDecimal(string value) => decimal.Parse(value, NumberStyles.Any, CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseDate(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    private static decimal? NullableDecimal(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : ParseDecimal(reader.GetString(ordinal));
    private static DateOnly? NullableDateOnly(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : DateOnly.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture);
    private static DateOnly? NullableDateOnlyFromTimestamp(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : DateOnly.FromDateTime(ParseDate(reader.GetString(ordinal)).UtcDateTime.Date);
    private static decimal ParsePositiveOrFallback(SqliteDataReader reader, int ordinal, decimal fallback)
    {
        if (reader.IsDBNull(ordinal)) return fallback;
        var value = ParseDecimal(reader.GetString(ordinal));
        return value > 0m ? value : fallback;
    }
    private static bool? NullableBool(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture) != 0;
    private static decimal AggregateDecimal(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return 0m;
        var text = Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
        return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 0m;
    }
    private static int AggregateInt(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return 0;
        return Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    private sealed record SierraPriceRepair(Guid FillId, Guid JournalId, decimal Price, decimal? High, decimal? Low);

    private sealed class OrderLifecycleIndex
    {
        private readonly Dictionary<string, OrderLifecycle> _byInternal = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, OrderLifecycle> _byExchange = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, OrderLifecycle> _byExecution = new(StringComparer.OrdinalIgnoreCase);

        public OrderLifecycleIndex(IReadOnlyList<OrderLifecycle> all)
        {
            All = all;
            foreach (var order in all)
            {
                if (!string.IsNullOrWhiteSpace(order.InternalOrderId)) _byInternal.TryAdd(Key(order.Account, order.InternalOrderId), order);
                if (!string.IsNullOrWhiteSpace(order.ExchangeOrderId)) _byExchange.TryAdd(Key(order.Account, order.ExchangeOrderId), order);
                if (!string.IsNullOrWhiteSpace(order.FillExecutionId)) _byExecution.TryAdd(Key(order.Account, order.FillExecutionId), order);
            }
        }

        public IReadOnlyList<OrderLifecycle> All { get; }

        public OrderLifecycle? Find(string account, string internalOrderId, string exchangeOrderId, string fillExecutionId)
        {
            if (!string.IsNullOrWhiteSpace(exchangeOrderId) && _byExchange.TryGetValue(Key(account, exchangeOrderId), out var byExchange)) return byExchange;
            if (!string.IsNullOrWhiteSpace(fillExecutionId) && _byExecution.TryGetValue(Key(account, fillExecutionId), out var byExecution)) return byExecution;
            if (!string.IsNullOrWhiteSpace(internalOrderId) && _byInternal.TryGetValue(Key(account, internalOrderId), out var byInternal)) return byInternal;
            return null;
        }

        private static string Key(string account, string value) => $"{account}\u001f{value}";
    }

    private sealed class OrderLifecycle
    {
        public string Account { get; init; } = string.Empty;
        public string Symbol { get; init; } = string.Empty;
        public string InternalOrderId { get; init; } = string.Empty;
        public string ParentOrderId { get; init; } = string.Empty;
        public string OrderType { get; init; } = string.Empty;
        public string Side { get; init; } = string.Empty;
        public string OpenClose { get; init; } = string.Empty;
        public decimal? InitialPrice { get; init; }
        public decimal? InitialPrice2 { get; init; }
        public DateTimeOffset SubmitUtc { get; init; }
        public DateTimeOffset LastUpdateUtc { get; init; }
        public string FinalStatus { get; init; } = string.Empty;
        public decimal? FillPrice { get; init; }
        public int? FilledQuantity { get; init; }
        public string FillExecutionId { get; init; } = string.Empty;
        public string ExchangeOrderId { get; init; } = string.Empty;
        public int ModifyCount { get; init; }
        public bool IsFilled { get; init; }
        public bool IsCanceled { get; init; }
        public bool IsPartial { get; init; }
    }

    private readonly record struct OrderReference(string InternalOrderId, string ExchangeOrderId, string FillExecutionId, int Quantity)
    {
        public static OrderReference From(Fill fill, int quantity) => new(fill.OrderId, fill.ExchangeOrderId, fill.FillExecutionId, quantity);
    }

    private readonly record struct TradeEnrichment(
        decimal PointValue,
        decimal TickSize,
        decimal? InitialStopPrice,
        decimal? InitialTargetPrice,
        decimal? InitialRiskPoints,
        decimal? InitialRiskCurrency,
        decimal? RMultiple,
        string ExitType,
        decimal? EntryOrderPrice,
        decimal? ExitOrderPrice,
        decimal? EntryChasePoints,
        decimal? ExitChasePoints);

    private sealed class PositionState
    {
        private PositionState(Fill fill, int direction, int quantity)
        {
            FirstOpeningFill = fill;
            Symbol = fill.Symbol; Instrument = string.IsNullOrWhiteSpace(fill.Instrument) ? InstrumentCatalog.ExtractRoot(fill.Symbol) : fill.Instrument; Account = fill.Account; Direction = direction > 0 ? "Long" : "Short"; PointValue = fill.PointValue > 0m ? fill.PointValue : InstrumentCatalog.Resolve(Instrument).PointValue; TickSize = fill.TickSize > 0m ? fill.TickSize : InstrumentCatalog.Resolve(Instrument).TickSize; ExchangeFeePerContract = fill.ExchangeFeePerContract; NfaFeePerContract = fill.NfaFeePerContract; ClearingFeePerContract = fill.ClearingFeePerContract; HasFeeBreakdown = fill.ExchangeFeePerContract.HasValue || fill.NfaFeePerContract.HasValue || fill.ClearingFeePerContract.HasValue; SignedQuantity = direction * quantity; OpenQuantity = quantity; MaxOpenQuantity = quantity; EntryCost = fill.Price * quantity; EntryUtc = fill.EventUtc; EntrySourceKey = fill.SourceKey; ImportBatchId = fill.ImportBatchId; SourceTimeframe = fill.SourceTimeframe; if (HasFeeBreakdown) AddBreakdownFees(fill, quantity); else Fees = fill.Fees; EntryReferences.Add(OrderReference.From(fill, quantity)); OpeningKeys.Add(fill.SourceKey.Trim()); Notes.Add(fill.Note); AddExcursion(fill, fill.Price, direction);
        }

        public string Symbol { get; }
        public string Instrument { get; }
        public string Account { get; }
        public string Direction { get; }
        public string SourceTimeframe { get; private set; }
        public decimal PointValue { get; }
        public decimal TickSize { get; }
        public int SignedQuantity { get; private set; }
        public int OpenQuantity { get; private set; }
        public int MaxOpenQuantity { get; private set; }
        public int ClosedQuantity { get; private set; }
        public decimal EntryCost { get; private set; }
        public decimal ClosedEntryCost { get; private set; }
        public decimal ExitCost { get; private set; }
        public decimal GrossPoints { get; private set; }
        public decimal GrossPnl { get; private set; }
        public decimal ExchangeFees { get; private set; }
        public decimal NfaFees { get; private set; }
        public decimal ClearingFees { get; private set; }
        public decimal Fees { get; private set; }
        private decimal? ExchangeFeePerContract { get; }
        private decimal? NfaFeePerContract { get; }
        private decimal? ClearingFeePerContract { get; }
        private bool HasFeeBreakdown { get; }
        public decimal? MaePoints { get; private set; }
        public decimal? MfePoints { get; private set; }
        public DateTimeOffset EntryUtc { get; }
        public Fill FirstOpeningFill { get; }
        public DateTimeOffset? FirstExitUtc { get; private set; }
        public DateTimeOffset? LastExitUtc { get; private set; }
        public string LastExitType { get; private set; } = string.Empty;
        public string EntrySourceKey { get; }
        public Guid? ImportBatchId { get; }
        public List<string> Notes { get; } = new();
        public List<Allocation> Allocations { get; } = new();
        public List<string> OpeningKeys { get; } = new();
        public List<OrderReference> EntryReferences { get; } = new();
        public List<OrderReference> ExitReferences { get; } = new();

        public static PositionState Start(Fill fill, int direction, int quantity) => new(fill, direction, quantity);

        public void AddOpening(Fill fill, int quantity)
        {
            if (string.IsNullOrWhiteSpace(SourceTimeframe)) SourceTimeframe = fill.SourceTimeframe;
            var total = OpenQuantity + quantity;
            EntryCost += fill.Price * quantity;
            OpenQuantity = total;
            SignedQuantity = Math.Sign(SignedQuantity) * total;
            MaxOpenQuantity = Math.Max(MaxOpenQuantity, total);
            if (HasFeeBreakdown) AddBreakdownFees(fill, quantity); else Fees += fill.Fees;
            EntryReferences.Add(OrderReference.From(fill, quantity));
            OpeningKeys.Add(fill.SourceKey.Trim());
            Notes.Add(fill.Note);
            AddExcursion(fill, EntryCost / Math.Max(1, OpenQuantity), Math.Sign(SignedQuantity));
        }

        public void Close(Fill fill, int quantity)
        {
            if (string.IsNullOrWhiteSpace(SourceTimeframe)) SourceTimeframe = fill.SourceTimeframe;
            var entryAverage = EntryCost / Math.Max(1, OpenQuantity);
            var direction = Math.Sign(SignedQuantity);
            var move = direction > 0 ? fill.Price - entryAverage : entryAverage - fill.Price;
            var feePortion = fill.Quantity == 0 ? 0m : fill.Fees * quantity / fill.Quantity;
            ClosedEntryCost += entryAverage * quantity;
            ExitCost += fill.Price * quantity;
            GrossPoints += move * quantity;
            GrossPnl += move * quantity * PointValue;
            if (HasFeeBreakdown) AddBreakdownFees(fill, quantity); else Fees += feePortion;
            ClosedQuantity += quantity;
            EntryCost -= entryAverage * quantity;
            OpenQuantity -= quantity;
            SignedQuantity = direction * OpenQuantity;
            FirstExitUtc ??= fill.EventUtc;
            LastExitUtc = fill.EventUtc;
            LastExitType = ClassifyExitType(fill.OrderType);
            Notes.Add(fill.Note);
            Allocations.Add(new Allocation(fill.SourceType, fill.SourceKey, quantity));
            ExitReferences.Add(OrderReference.From(fill, quantity));
            AddExcursion(fill, entryAverage, direction);
        }

        private void AddExcursion(Fill fill, decimal entryAverage, int direction)
        {
            var high = fill.High ?? fill.Price;
            var low = fill.Low ?? fill.Price;
            var favorable = direction > 0 ? high - entryAverage : entryAverage - low;
            var adverse = direction > 0 ? entryAverage - low : high - entryAverage;
            MfePoints = Math.Max(MfePoints ?? 0m, favorable);
            MaePoints = Math.Max(MaePoints ?? 0m, adverse);
        }

        private void AddBreakdownFees(Fill fill, int quantity)
        {
            var exchange = (fill.ExchangeFeePerContract ?? ExchangeFeePerContract ?? 0m) * quantity;
            var nfa = (fill.NfaFeePerContract ?? NfaFeePerContract ?? 0m) * quantity;
            var clearing = (fill.ClearingFeePerContract ?? ClearingFeePerContract ?? 0m) * quantity;
            ExchangeFees += exchange;
            NfaFees += nfa;
            ClearingFees += clearing;
            Fees += exchange + nfa + clearing;
        }
    }

    private readonly record struct Allocation(string SourceType, string SourceKey, int Quantity);
}
