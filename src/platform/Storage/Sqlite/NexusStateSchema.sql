CREATE TABLE state_identity (
    singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
    instance_id TEXT NOT NULL,
    format_version INTEGER NOT NULL,
    recovery_reason TEXT,
    preserved_database TEXT,
    recovery_acknowledged_at TEXT,
    history_rebuild_pending INTEGER NOT NULL CHECK(history_rebuild_pending IN (0,1))
) STRICT;

CREATE TABLE runtime_payloads (
    reference TEXT PRIMARY KEY NOT NULL,
    digest TEXT NOT NULL CHECK(length(digest)=64),
    bytes BLOB NOT NULL CHECK(length(bytes)<=2097152)
) STRICT;

CREATE TABLE initial_extension_state (
    singleton INTEGER PRIMARY KEY CHECK(singleton=1),
    state_json BLOB NOT NULL CHECK(length(state_json) BETWEEN 1 AND 1048576)
) STRICT;

CREATE TABLE operation_state_versions (
    journal_id TEXT NOT NULL REFERENCES operation_journals(journal_id) ON DELETE CASCADE,
    revision INTEGER NOT NULL CHECK(revision>=1),
    document_json BLOB NOT NULL CHECK(length(document_json) BETWEEN 1 AND 2097152),
    PRIMARY KEY(journal_id,revision)
) STRICT, WITHOUT ROWID;

CREATE TABLE configuration_edit_outputs (
    journal_id TEXT PRIMARY KEY REFERENCES operation_journals(journal_id) ON DELETE CASCADE,
    digest TEXT NOT NULL CHECK(length(digest)=64),
    output_json BLOB NOT NULL CHECK(length(output_json) BETWEEN 1 AND 2097152)
) STRICT, WITHOUT ROWID;

-- Rebuildable projections.
CREATE TABLE history_runs (
    run_id TEXT PRIMARY KEY,
    started_at TEXT NOT NULL,
    relative_path TEXT NOT NULL UNIQUE,
    outcome TEXT NOT NULL,
    summary_json TEXT NOT NULL
) STRICT;
CREATE INDEX history_runs_page ON history_runs (started_at DESC, run_id DESC);
CREATE TABLE run_records (
    run_id TEXT PRIMARY KEY NOT NULL CHECK(length(run_id) = 36),
    automation_id TEXT NOT NULL CHECK(length(automation_id) = 36),
    user_id TEXT CHECK(user_id IS NULL OR length(user_id) = 36),
    ended_at_utc_ticks INTEGER NOT NULL CHECK(ended_at_utc_ticks > 0),
    duration_milliseconds INTEGER CHECK(duration_milliseconds BETWEEN 0 AND 31536000000),
    attempt_id TEXT NOT NULL UNIQUE CHECK(length(attempt_id) = 36),
    attempt_ordinal INTEGER NOT NULL CHECK(attempt_ordinal >= 1),
    engine_outcome INTEGER NOT NULL CHECK(engine_outcome BETWEEN 0 AND 5),
    business_outcome INTEGER NOT NULL CHECK(business_outcome BETWEEN 0 AND 5),
    lifecycle_outcome INTEGER NOT NULL CHECK(lifecycle_outcome BETWEEN 2 AND 6),
    recovery_outcome INTEGER NOT NULL CHECK(recovery_outcome IN (0,2,3)),
    reason_code TEXT NOT NULL CHECK(length(reason_code) BETWEEN 1 AND 80),
    duration_kind INTEGER NOT NULL CHECK(duration_kind BETWEEN 0 AND 2),
    end_time_kind INTEGER NOT NULL CHECK(end_time_kind BETWEEN 0 AND 2),
    history_retired_at_utc_ticks INTEGER CHECK(history_retired_at_utc_ticks>0),
    CHECK((duration_kind=2)=(duration_milliseconds IS NULL)),
    CHECK((duration_kind=0)=(end_time_kind=0))) STRICT;

CREATE INDEX run_records_ended ON run_records(ended_at_utc_ticks DESC,run_id DESC);

CREATE INDEX run_records_automation_ended ON run_records(automation_id,ended_at_utc_ticks DESC,run_id DESC);

CREATE INDEX run_records_user_ended ON run_records(user_id,ended_at_utc_ticks DESC,run_id DESC);

CREATE INDEX run_records_business_ended ON run_records(business_outcome,ended_at_utc_ticks DESC,run_id DESC);

CREATE TABLE script_run_records (
    run_id TEXT NOT NULL REFERENCES run_records(run_id),
    script_id TEXT NOT NULL CHECK(length(script_id)=36),
    business_outcome INTEGER NOT NULL CHECK(business_outcome BETWEEN 0 AND 5),
    PRIMARY KEY(run_id,script_id)
) STRICT, WITHOUT ROWID;

CREATE TABLE account_run_records (
    ended_at_utc_ticks INTEGER NOT NULL,
    run_id TEXT NOT NULL REFERENCES run_records(run_id),
    user_id TEXT NOT NULL CHECK(length(user_id)=36),
    engine_outcome INTEGER NOT NULL CHECK(engine_outcome BETWEEN 0 AND 5),
    business_outcome INTEGER NOT NULL CHECK(business_outcome BETWEEN 0 AND 5),
    lifecycle_outcome INTEGER NOT NULL CHECK(lifecycle_outcome BETWEEN 2 AND 6),
    reason_code TEXT NOT NULL CHECK(length(reason_code) BETWEEN 1 AND 80),
    PRIMARY KEY(run_id,user_id)) STRICT;

CREATE INDEX account_run_records_user ON account_run_records(user_id,ended_at_utc_ticks,run_id);

CREATE VIEW account_history AS
    SELECT a.run_id,r.automation_id,a.user_id,a.ended_at_utc_ticks,r.duration_milliseconds,r.attempt_id,r.attempt_ordinal,
        a.engine_outcome,a.business_outcome,a.lifecycle_outcome,r.recovery_outcome,a.reason_code,r.duration_kind,r.end_time_kind,r.history_retired_at_utc_ticks
    FROM run_records r JOIN account_run_records a ON a.run_id=r.run_id
    UNION ALL SELECT r.* FROM run_records r WHERE NOT EXISTS(SELECT 1 FROM account_run_records a WHERE a.run_id=r.run_id);

CREATE TABLE history_steps (
    run_id TEXT NOT NULL REFERENCES history_runs ON DELETE CASCADE,
    attempt INTEGER NOT NULL,
    step INTEGER NOT NULL,
    account_id TEXT,
    binding_id TEXT,
    outcome TEXT NOT NULL,
    PRIMARY KEY (run_id, attempt, step)
) STRICT;
CREATE INDEX history_steps_account ON history_steps (account_id, run_id);
CREATE TABLE run_judgements (
    run_id TEXT NOT NULL,
    attempt_id TEXT NOT NULL,
    job_name TEXT NOT NULL,
    judgement_json TEXT NOT NULL,
    PRIMARY KEY (run_id, attempt_id, job_name)
) STRICT;
CREATE TABLE run_media_retirements (
    run_id TEXT NOT NULL,
    kind INTEGER NOT NULL CHECK(kind IN (0,1)),
    PRIMARY KEY (run_id, kind)
) STRICT;
CREATE TABLE run_log_files (
    run_id TEXT NOT NULL,
    attempt_id TEXT NOT NULL,
    step_id TEXT NOT NULL,
    role INTEGER NOT NULL CHECK(role BETWEEN 0 AND 2),
    ordinal INTEGER NOT NULL CHECK(ordinal BETWEEN 1 AND 99),
    record_json TEXT NOT NULL,
    PRIMARY KEY (run_id, attempt_id, step_id, role, ordinal)
) STRICT;
CREATE TABLE run_images (
    run_id TEXT NOT NULL,
    attempt_id TEXT NOT NULL,
    position INTEGER NOT NULL CHECK(position BETWEEN 0 AND 4095),
    capture_id TEXT NOT NULL,
    record_json TEXT NOT NULL,
    PRIMARY KEY (run_id, attempt_id, position),
    UNIQUE (run_id, attempt_id, capture_id)
) STRICT;
CREATE TABLE binding_latest_results (
    binding_id TEXT NOT NULL,
    user_id TEXT NOT NULL,
    script_id TEXT NOT NULL,
    run_id TEXT NOT NULL REFERENCES history_runs ON DELETE CASCADE,
    ended_at_utc_ticks INTEGER NOT NULL,
    tone TEXT NOT NULL,
    reason TEXT NOT NULL,
    PRIMARY KEY(binding_id,user_id,script_id)
) STRICT;
CREATE TABLE binding_history_successes (
    run_id TEXT NOT NULL REFERENCES history_runs ON DELETE CASCADE,
    binding_id TEXT NOT NULL,
    started_at_utc_ticks INTEGER NOT NULL CHECK(started_at_utc_ticks > 0),
    PRIMARY KEY (run_id, binding_id)
) STRICT;
CREATE INDEX binding_history_successes_day ON binding_history_successes (binding_id, started_at_utc_ticks);

-- Execution and external-side-effect facts. History files cannot reconstruct these.
CREATE TABLE operation_deduplication (
    subject TEXT NOT NULL,
    operation_id TEXT NOT NULL,
    request_digest TEXT NOT NULL,
    receipt_json TEXT,
    PRIMARY KEY (subject, operation_id),
    UNIQUE (operation_id)
) STRICT;
CREATE INDEX secret_operation_result ON operation_deduplication(json_extract(receipt_json,'$.secretId'))
    WHERE json_valid(receipt_json) AND json_extract(receipt_json,'$.kind')='secret.change';

CREATE TABLE notification_deliveries (
    operation_id TEXT PRIMARY KEY,
    source_operation_id TEXT NOT NULL REFERENCES operations(operation_id),
    run_id TEXT,
    task_id TEXT NOT NULL,
    status TEXT NOT NULL CHECK(status IN ('Pending','Sending','Succeeded','Failed','Unknown')),
    payload_json TEXT NOT NULL,
    attempts INTEGER NOT NULL DEFAULT 0 CHECK(attempts>=0),
    next_attempt_at INTEGER,
    updated_at TEXT NOT NULL,
    last_error TEXT,
    protocol_status INTEGER,
    CHECK(status!='Pending' OR next_attempt_at IS NOT NULL)
) STRICT;
CREATE INDEX notification_deliveries_due ON notification_deliveries(next_attempt_at,operation_id) WHERE status='Pending';
CREATE INDEX notification_deliveries_terminal_summary
    ON notification_deliveries(updated_at,task_id,status,operation_id) WHERE status IN ('Succeeded','Failed');
CREATE INDEX notification_deliveries_run ON notification_deliveries(run_id,status) WHERE run_id IS NOT NULL;

CREATE TABLE notification_test_results (
    operation_id TEXT PRIMARY KEY REFERENCES operations(operation_id),
    subject_id TEXT NOT NULL,
    delivery_id TEXT NOT NULL UNIQUE REFERENCES notification_deliveries(operation_id)
) STRICT;

CREATE TABLE active_backups (
    run_id TEXT PRIMARY KEY,
    backup_complete INTEGER NOT NULL CHECK (backup_complete IN (0, 1)),
    manifest_relative_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
    updated_at TEXT NOT NULL
) STRICT;
CREATE TABLE active_backup_resources (
    journal_id TEXT PRIMARY KEY,
    run_id TEXT NOT NULL REFERENCES active_backups ON DELETE CASCADE,
    binding_id TEXT NOT NULL,
    script_id TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    declaration_index INTEGER NOT NULL,
    root_id TEXT NOT NULL,
    relative_path TEXT NOT NULL,
    parent_identity_json TEXT NOT NULL,
    original_state TEXT NOT NULL CHECK (original_state IN ('file','directory','missing')),
    original_tree_json TEXT NOT NULL,
    stopped_tree_json TEXT,
    restored INTEGER NOT NULL DEFAULT 0 CHECK (restored IN (0, 1))
) STRICT;
CREATE INDEX active_backup_resources_run ON active_backup_resources(run_id);

-- Protected credential ownership and publication facts.
CREATE TABLE extension_assets_rebuilt (
    extension_id TEXT PRIMARY KEY NOT NULL
) STRICT;

CREATE TABLE secret_payloads (
    secret_id TEXT PRIMARY KEY NOT NULL CHECK(length(secret_id)=36),
    preparation_operation_id TEXT NOT NULL CHECK(length(preparation_operation_id)=36),
    protection_scheme TEXT NOT NULL,
    owner_sid TEXT NOT NULL,
    digest TEXT NOT NULL CHECK(length(digest)=64),
    size_bytes INTEGER NOT NULL CHECK(size_bytes BETWEEN 1 AND 1048576),
    state TEXT NOT NULL CHECK(state IN ('prepared','committed','retired'))) STRICT;

CREATE TABLE secrets (
    secret_id TEXT UNIQUE CHECK(secret_id IS NULL OR length(secret_id)=36),
    owner_kind TEXT NOT NULL CHECK(owner_kind IN ('extension','host','notificationTask')),
    owner_id TEXT NOT NULL,
    subject_id TEXT NOT NULL CHECK(length(subject_id)=36),
    field TEXT NOT NULL,
    revision INTEGER NOT NULL CHECK(revision>=0),
    updated_at TEXT NOT NULL,
    PRIMARY KEY(owner_kind,owner_id,subject_id,field),
    CHECK(owner_kind!='host' OR (owner_id=subject_id AND field IN ('proxy-password','control-bearer'))),
    CHECK(owner_kind!='notificationTask' OR (length(owner_id)=36 AND field IN
        ('webhook-url','webhook-secret','feishu-app-secret','slack-bot-token','smtp-password')))) STRICT;

CREATE TABLE secret_retirements (
    secret_id TEXT PRIMARY KEY NOT NULL REFERENCES secret_payloads(secret_id),
    operation_id TEXT NOT NULL,
    journal_id TEXT UNIQUE,
    state TEXT NOT NULL CHECK(state IN ('planned','unverified')),
    CHECK((state='planned' AND journal_id IS NOT NULL) OR (state='unverified' AND journal_id IS NULL)),
    FOREIGN KEY(journal_id) REFERENCES operation_journals(journal_id) DEFERRABLE INITIALLY DEFERRED,
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE secret_document_publications (
    operation_id TEXT PRIMARY KEY,
    receipt_json TEXT NOT NULL,
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE operations (
    operation_id TEXT PRIMARY KEY NOT NULL CHECK(length(operation_id) = 36),
    subject_id TEXT NOT NULL CHECK(length(subject_id) BETWEEN 1 AND 256),
    request_digest TEXT NOT NULL CHECK(length(request_digest) = 64),
    operation_kind TEXT NOT NULL CHECK(length(operation_kind) BETWEEN 1 AND 120),
    status TEXT NOT NULL CHECK(status IN ('accepted', 'completed')),
    created_at TEXT NOT NULL,
    initial_journal_id TEXT REFERENCES operation_journals(journal_id)) STRICT;

CREATE TABLE operation_journals (
    journal_id TEXT PRIMARY KEY NOT NULL CHECK(length(journal_id) = 36),
    operation_id TEXT NOT NULL REFERENCES operations(operation_id),
    operation_kind TEXT NOT NULL CHECK(operation_kind IN ('configExchange','configEdit','fileCleanup','runAttempt','updateApply','extensionApply')),
    phase TEXT NOT NULL CHECK(phase IN ('prepared','applying','applied','reverting','reverted','committed','quarantined')),
    revision INTEGER NOT NULL CHECK(revision >= 1),
    plan_path TEXT NOT NULL,
    plan_digest TEXT NOT NULL CHECK(length(plan_digest) = 64),
    created_at TEXT NOT NULL) STRICT;

CREATE INDEX operation_journals_phase ON operation_journals(phase,created_at);

CREATE TABLE journal_writers (
    journal_id TEXT NOT NULL REFERENCES operation_journals(journal_id),
    writer_id TEXT NOT NULL CHECK(length(writer_id)=36),
    process_id INTEGER NOT NULL CHECK(process_id>0),
    created_file_time INTEGER NOT NULL CHECK(created_file_time>0),
    image_path TEXT NOT NULL CHECK(length(image_path) BETWEEN 1 AND 32767),
    image_sha256 TEXT NOT NULL CHECK(length(image_sha256)=64),
    user_sid TEXT NOT NULL CHECK(length(user_sid) BETWEEN 1 AND 256),
    elevated INTEGER NOT NULL CHECK(elevated IN (0,1)),
    PRIMARY KEY(journal_id,writer_id)) STRICT;

CREATE TABLE journal_writer_jobs (
    journal_id TEXT NOT NULL,
    writer_id TEXT NOT NULL,
    job_name TEXT NOT NULL CHECK(length(job_name)=50),
    session_id INTEGER NOT NULL CHECK(session_id>=0),
    PRIMARY KEY(journal_id,writer_id,job_name),
    FOREIGN KEY(journal_id,writer_id) REFERENCES journal_writers(journal_id,writer_id)) STRICT;

CREATE TABLE journal_effect_gates (
    journal_id TEXT PRIMARY KEY NOT NULL REFERENCES operation_journals(journal_id),
    state TEXT NOT NULL CHECK(state IN ('unentered','entered','sealed')),
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9007199254740991)) STRICT;

CREATE TABLE journal_writer_job_roots (
    journal_id TEXT NOT NULL,
    writer_id TEXT NOT NULL,
    job_name TEXT NOT NULL,
    process_id INTEGER NOT NULL CHECK(process_id>0),
    created_file_time INTEGER NOT NULL CHECK(created_file_time>0),
    image_path TEXT NOT NULL,
    image_sha256 TEXT NOT NULL CHECK(length(image_sha256) IN (0,64)),
    user_sid TEXT NOT NULL,
    elevated INTEGER NOT NULL CHECK(elevated IN (0,1)),
    CHECK((length(image_sha256)=0 AND user_sid='' AND elevated=0) OR
          (length(image_sha256)=64 AND length(user_sid) BETWEEN 1 AND 256)),
    PRIMARY KEY(journal_id,writer_id,job_name),
    FOREIGN KEY(journal_id,writer_id,job_name) REFERENCES journal_writer_jobs(journal_id,writer_id,job_name)) STRICT;

CREATE TABLE execution_target_command_jobs (
    journal_id TEXT NOT NULL,
    command_id TEXT NOT NULL CHECK(length(command_id)=36),
    step_id TEXT NOT NULL CHECK(length(step_id) BETWEEN 1 AND 80),
    command_sequence INTEGER NOT NULL CHECK(command_sequence BETWEEN 0 AND 1023),
    job_name TEXT NOT NULL CHECK(length(job_name)=50),
    writer_id TEXT NOT NULL,
    document_json TEXT NOT NULL CHECK(length(document_json) BETWEEN 1 AND 2097152),
    PRIMARY KEY(journal_id,command_id),
    UNIQUE(journal_id,command_id,command_sequence),
    UNIQUE(journal_id,job_name),
    FOREIGN KEY(journal_id,writer_id) REFERENCES journal_writers(journal_id,writer_id)) STRICT;

CREATE TABLE execution_target_job_roots (
    journal_id TEXT NOT NULL,
    target_id TEXT NOT NULL CHECK(length(target_id)=36),
    step_id TEXT NOT NULL CHECK(length(step_id) BETWEEN 1 AND 80),
    job_name TEXT NOT NULL CHECK(length(job_name)=50),
    writer_id TEXT NOT NULL,
    session_id INTEGER NOT NULL CHECK(session_id>=0),
    total_plan_sha256 TEXT NOT NULL CHECK(length(total_plan_sha256)=64),
    process_id INTEGER NOT NULL CHECK(process_id>0),
    created_file_time INTEGER NOT NULL CHECK(created_file_time>0),
    image_path TEXT NOT NULL CHECK(length(image_path) BETWEEN 1 AND 32767),
    image_sha256 TEXT NOT NULL CHECK(length(image_sha256) IN (0,64)),
    user_sid TEXT NOT NULL CHECK(length(user_sid)<=256),
    elevated INTEGER NOT NULL CHECK(elevated IN (0,1)),
    command_sequence INTEGER CHECK(command_sequence BETWEEN 0 AND 1023),
    CHECK((command_sequence IS NULL AND image_sha256='' AND user_sid='' AND elevated=0) OR
          (command_sequence IS NOT NULL AND length(image_sha256)=64 AND length(user_sid) BETWEEN 1 AND 256)),
    PRIMARY KEY(journal_id,target_id),
    UNIQUE(journal_id,job_name),
    FOREIGN KEY(journal_id,writer_id) REFERENCES journal_writers(journal_id,writer_id),
    FOREIGN KEY(journal_id,target_id,command_sequence)
        REFERENCES execution_target_command_jobs(journal_id,command_id,command_sequence)) STRICT;

CREATE TABLE journal_writer_job_closures (
    journal_id TEXT NOT NULL,
    writer_id TEXT NOT NULL,
    job_name TEXT NOT NULL,
    plan_path TEXT NOT NULL,
    plan_digest TEXT NOT NULL CHECK(length(plan_digest)=64),
    plan_size INTEGER NOT NULL CHECK(plan_size BETWEEN 1 AND 2097152),
    closure_json BLOB NOT NULL CHECK(length(closure_json)=plan_size),
    PRIMARY KEY(journal_id,writer_id,job_name),
    FOREIGN KEY(journal_id,writer_id,job_name) REFERENCES journal_writer_jobs(journal_id,writer_id,job_name)) STRICT;

CREATE TABLE journal_resources (
    journal_id TEXT NOT NULL REFERENCES operation_journals(journal_id),
    resource_key TEXT NOT NULL CHECK(length(resource_key) BETWEEN 1 AND 512),
    PRIMARY KEY(journal_id,resource_key)) STRICT;

CREATE TABLE journal_resource_claims (
    journal_id TEXT NOT NULL,
    resource_key TEXT NOT NULL,
    mode INTEGER NOT NULL CHECK(mode IN (0,1)),
    PRIMARY KEY(journal_id,resource_key),
    FOREIGN KEY(journal_id,resource_key) REFERENCES journal_resources(journal_id,resource_key)) STRICT;

CREATE TABLE file_effects (
    journal_id TEXT NOT NULL REFERENCES operation_journals(journal_id),
    step_id TEXT NOT NULL CHECK(length(step_id) BETWEEN 1 AND 80),
    action TEXT NOT NULL CHECK(action IN ('preserveOriginal','installCandidate','retireCandidate','restoreOriginal','removeOwned')),
    state TEXT NOT NULL CHECK(state IN ('pending','started','completed','notExecuted','quarantined','reverted')),
    intent_digest TEXT NOT NULL CHECK(length(intent_digest) = 64),
    receipt_digest TEXT CHECK(receipt_digest IS NULL OR length(receipt_digest) = 64),
    PRIMARY KEY(journal_id,step_id)) STRICT;

CREATE TRIGGER file_effect_reverted_insert
BEFORE INSERT ON file_effects WHEN NEW.state='reverted'
BEGIN SELECT RAISE(ABORT,'file_effect_reverted_requires_original'); END;

CREATE TRIGGER file_effect_reverted_update
BEFORE UPDATE OF state ON file_effects
WHEN NEW.state='reverted' AND NOT (
    OLD.state IN ('pending','started') AND NEW.journal_id=OLD.journal_id AND NEW.step_id=OLD.step_id
    AND NEW.action=OLD.action AND NEW.intent_digest=OLD.intent_digest
    AND NEW.action IN ('preserveOriginal','installCandidate') AND NEW.receipt_digest IS NOT NULL
    AND EXISTS(SELECT 1 FROM operation_journals j JOIN journal_effect_gates g USING(journal_id)
        WHERE j.journal_id=NEW.journal_id AND j.operation_kind='extensionApply'
        AND j.phase='reverted' AND g.state='entered'))
BEGIN SELECT RAISE(ABORT,'file_effect_reverted_unbound'); END;

CREATE TRIGGER file_effect_reverted_journal
BEFORE UPDATE OF operation_kind,phase ON operation_journals
WHEN EXISTS(SELECT 1 FROM file_effects f WHERE f.journal_id=OLD.journal_id AND f.state='reverted')
    AND NOT (NEW.operation_kind='extensionApply' AND NEW.phase IN ('reverted','committed'))
BEGIN SELECT RAISE(ABORT,'file_effect_reverted_journal_unbound'); END;

CREATE TABLE resource_isolations (
    resource_key TEXT NOT NULL,
    journal_id TEXT NOT NULL REFERENCES operation_journals(journal_id),
    scope_quality TEXT NOT NULL CHECK(scope_quality IN ('verified','unknown')),
    reason_code TEXT NOT NULL,
    PRIMARY KEY(resource_key,journal_id)) STRICT;

CREATE INDEX resource_isolations_journal ON resource_isolations(journal_id,resource_key);

CREATE TABLE recovery_index_state (
    singleton INTEGER PRIMARY KEY CHECK(singleton = 1),
    ready INTEGER NOT NULL CHECK(ready IN (0,1)),
    revision INTEGER NOT NULL CHECK(revision >= 1)) STRICT;

CREATE TABLE execution_binding_successes (
    run_id TEXT NOT NULL CHECK(length(run_id)=36),
    binding_id TEXT NOT NULL CHECK(length(binding_id)=36),
    journal_id TEXT NOT NULL REFERENCES operation_journals(journal_id),
    started_at_utc_ticks INTEGER NOT NULL CHECK(started_at_utc_ticks>0),
    PRIMARY KEY(run_id,binding_id)) STRICT;

CREATE INDEX execution_binding_successes_day ON execution_binding_successes(binding_id,started_at_utc_ticks);

CREATE TABLE execution_provider_launcher_roots (
    journal_id TEXT NOT NULL REFERENCES operation_journals(journal_id),
    launcher_id TEXT NOT NULL CHECK(length(launcher_id)=36),
    step_id TEXT NOT NULL,
    job_name TEXT NOT NULL CHECK(length(job_name)=50),
    writer_id TEXT NOT NULL,
    session_id INTEGER NOT NULL CHECK(session_id>=0),
    total_plan_sha256 TEXT NOT NULL CHECK(length(total_plan_sha256)=64),
    activation_id TEXT NOT NULL CHECK(length(activation_id)=36),
    extension_id TEXT NOT NULL,
    entry_id TEXT NOT NULL,
    process_id INTEGER NOT NULL CHECK(process_id>0),
    created_file_time INTEGER NOT NULL CHECK(created_file_time>0),
    image_path TEXT NOT NULL,
    image_sha256 TEXT NOT NULL CHECK(length(image_sha256)=64),
    user_sid TEXT NOT NULL,
    elevated INTEGER NOT NULL CHECK(elevated IN (0,1)),
    PRIMARY KEY(journal_id,launcher_id),
    UNIQUE(journal_id,job_name),
    FOREIGN KEY(journal_id,writer_id) REFERENCES journal_writers(journal_id,writer_id)) STRICT;

CREATE TABLE execution_provider_launcher_ended (
    journal_id TEXT NOT NULL,
    launcher_id TEXT NOT NULL,
    operation_id TEXT NOT NULL UNIQUE REFERENCES operations(operation_id),
    retained_path TEXT NOT NULL,
    retained_size INTEGER NOT NULL CHECK(retained_size BETWEEN 1 AND 2097152),
    retained_sha256 TEXT NOT NULL CHECK(length(retained_sha256)=64),
    artifact_path TEXT NOT NULL,
    artifact_size INTEGER NOT NULL CHECK(artifact_size BETWEEN 1 AND 2097152),
    artifact_sha256 TEXT NOT NULL CHECK(length(artifact_sha256)=64),
    PRIMARY KEY(journal_id,launcher_id),
    FOREIGN KEY(journal_id,launcher_id) REFERENCES execution_provider_launcher_roots(journal_id,launcher_id)) STRICT;

CREATE TABLE schedule_state (
    occurrence_id TEXT PRIMARY KEY,
    minute_id TEXT REFERENCES schedule_state(occurrence_id),
    utc_minute INTEGER NOT NULL,
    revision INTEGER UNIQUE,
    settings_revision INTEGER NOT NULL,
    document_json TEXT NOT NULL,
    run_id TEXT UNIQUE,
    start_operation_id TEXT UNIQUE,
    waiting INTEGER NOT NULL DEFAULT 0 CHECK(waiting IN (0,1)),
    reason_code TEXT,
    CHECK((minute_id IS NULL AND revision IS NOT NULL AND run_id IS NULL AND start_operation_id IS NULL AND waiting=0)
        OR (minute_id IS NOT NULL AND revision IS NULL AND run_id IS NOT NULL AND start_operation_id IS NOT NULL))
) STRICT;
CREATE INDEX schedule_state_waiting ON schedule_state(utc_minute,occurrence_id) WHERE waiting=1;

CREATE TABLE execution_run_budget_states (
    run_id TEXT PRIMARY KEY NOT NULL CHECK(length(run_id)=36),
    last_operation_id TEXT NOT NULL UNIQUE REFERENCES operations(operation_id),
    observation_count INTEGER NOT NULL CHECK(observation_count BETWEEN 1 AND 4096)) STRICT;

CREATE TABLE execution_run_budget_observations (
    operation_id TEXT PRIMARY KEY NOT NULL REFERENCES operations(operation_id),
    run_id TEXT NOT NULL CHECK(length(run_id)=36),
    ordinal INTEGER NOT NULL CHECK(ordinal BETWEEN 0 AND 4095),
    document_json TEXT NOT NULL CHECK(length(document_json) BETWEEN 2 AND 2097152),
    journal_id TEXT REFERENCES operation_journals(journal_id),
    UNIQUE(run_id,ordinal)) STRICT;

CREATE TABLE execution_start_sources (
    operation_id TEXT PRIMARY KEY NOT NULL REFERENCES operations(operation_id),
    subject_id TEXT NOT NULL CHECK(length(subject_id) BETWEEN 1 AND 256),
    run_id TEXT NOT NULL CHECK(length(run_id)=36),
    journal_id TEXT NOT NULL UNIQUE REFERENCES operation_journals(journal_id),
    request_json TEXT NOT NULL CHECK(length(request_json) BETWEEN 2 AND 2097152),
    retry_source_operation_id TEXT REFERENCES execution_start_sources(operation_id),
    attempt_ordinal INTEGER NOT NULL CHECK(attempt_ordinal BETWEEN 1 AND 99),
    UNIQUE(run_id,attempt_ordinal),
    CHECK(retry_source_operation_id IS NULL OR retry_source_operation_id!=operation_id)) STRICT;

CREATE INDEX execution_start_sources_run ON execution_start_sources(run_id,operation_id);

CREATE TABLE pending_retries (
    operation_id TEXT PRIMARY KEY NOT NULL REFERENCES operations(operation_id),
    run_id TEXT NOT NULL CHECK(length(run_id)=36),
    previous_attempt_id TEXT NOT NULL UNIQUE,
    previous_journal_id TEXT NOT NULL REFERENCES operation_journals(journal_id),
    next_operation_id TEXT NOT NULL UNIQUE CHECK(length(next_operation_id)=36),
    next_attempt_id TEXT NOT NULL UNIQUE CHECK(length(next_attempt_id)=36),
    next_journal_id TEXT NOT NULL UNIQUE CHECK(length(next_journal_id)=36),
    next_ordinal INTEGER NOT NULL CHECK(next_ordinal BETWEEN 2 AND 99),
    document_json TEXT NOT NULL CHECK(length(document_json) BETWEEN 2 AND 2097152),
    due_at TEXT GENERATED ALWAYS AS (json_extract(document_json,'$.frozen.notBefore')) STORED,
    outcome_operation_id TEXT UNIQUE REFERENCES operations(operation_id),
    reason_code TEXT CHECK(reason_code IN ('retry_budget_unknown','retry_budget_exhausted','retry_sources_unavailable','retry_authority_revoked','retry_run_cancelled')),
    CHECK((outcome_operation_id IS NULL)=(reason_code IS NULL)),
    UNIQUE(run_id,next_ordinal),
    FOREIGN KEY(previous_attempt_id) REFERENCES attempt_receipts(attempt_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE INDEX pending_retries_due ON pending_retries(due_at,run_id,next_ordinal) WHERE outcome_operation_id IS NULL;

CREATE TABLE startup_queue (
    occurrence_id TEXT PRIMARY KEY,
    generation TEXT REFERENCES startup_queue(occurrence_id),
    queue_id TEXT,
    run_id TEXT UNIQUE,
    start_operation_id TEXT UNIQUE,
    reason_code TEXT,
    document_json TEXT,
    UNIQUE(generation,queue_id),
    CHECK((generation IS NULL AND document_json IS NOT NULL AND queue_id IS NULL)
        OR (generation IS NOT NULL AND document_json IS NULL AND queue_id IS NOT NULL))
) STRICT;

CREATE TABLE completion_candidates (
    run_id TEXT PRIMARY KEY CHECK(length(run_id)=36),
    operation_id TEXT NOT NULL UNIQUE REFERENCES operations(operation_id),
    attempt_id TEXT NOT NULL UNIQUE,
    subject_id TEXT NOT NULL,
    intent_json TEXT NOT NULL CHECK(length(intent_json) BETWEEN 1 AND 2097152),
    total_plan_path TEXT NOT NULL,
    total_plan_size INTEGER NOT NULL CHECK(total_plan_size BETWEEN 1 AND 2097152),
    total_plan_sha256 TEXT NOT NULL CHECK(length(total_plan_sha256)=64),
    owner_generation TEXT NOT NULL CHECK(length(owner_generation)=36),
    FOREIGN KEY(attempt_id) REFERENCES attempt_receipts(attempt_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE completion_candidate_outcomes (
    run_id TEXT PRIMARY KEY REFERENCES completion_candidates(run_id),
    reason_code TEXT NOT NULL CHECK(length(reason_code) BETWEEN 1 AND 80)) STRICT;

CREATE TABLE completion_actions (
    operation_id TEXT PRIMARY KEY REFERENCES operations(operation_id),
    subject_id TEXT NOT NULL,
    request_digest TEXT NOT NULL CHECK(length(request_digest)=64),
    frozen_json TEXT NOT NULL CHECK(length(frozen_json) BETWEEN 1 AND 2097152)) STRICT;

CREATE TABLE completion_action_members (
    operation_id TEXT NOT NULL REFERENCES completion_actions(operation_id),
    run_id TEXT NOT NULL UNIQUE REFERENCES completion_candidates(run_id),
    PRIMARY KEY(operation_id,run_id)) STRICT;

CREATE TABLE completion_action_transitions (
    operation_id TEXT NOT NULL REFERENCES completion_actions(operation_id),
    ordinal INTEGER NOT NULL CHECK(ordinal BETWEEN 0 AND 16),
    snapshot_json TEXT NOT NULL CHECK(length(snapshot_json) BETWEEN 1 AND 2097152),
    PRIMARY KEY(operation_id,ordinal)) STRICT;

CREATE TABLE plugin_work_runs (
    run_key TEXT PRIMARY KEY,
    kind TEXT NOT NULL CHECK(kind IN ('scheduled','manual','effect','identity')),
    operation_id TEXT UNIQUE REFERENCES operations(operation_id),
    minute_id TEXT REFERENCES schedule_state(occurrence_id),
    extension_id TEXT NOT NULL,
    provider_id TEXT,
    task_id TEXT,
    local_date TEXT,
    local_minute INTEGER,
    relative_path TEXT,
    size_bytes INTEGER,
    sha256 TEXT,
    begin_json TEXT,
    close_json TEXT,
    result_json TEXT,
    payload_json TEXT,
    effect_key TEXT UNIQUE,
    parent_key TEXT REFERENCES plugin_work_runs(run_key),
    effect_status TEXT CHECK(effect_status IN ('acquired','submitted','confirmed')),
    owner_json TEXT,
    evidence_code TEXT,
    UNIQUE(extension_id,provider_id,task_id,local_date,local_minute),
    CHECK((kind IN ('scheduled','manual') AND operation_id IS NOT NULL AND relative_path IS NOT NULL AND size_bytes IS NOT NULL AND sha256 IS NOT NULL)
        OR (kind IN ('effect','identity') AND operation_id IS NULL AND payload_json IS NOT NULL))
) STRICT;
CREATE INDEX plugin_work_tasks ON plugin_work_runs(kind,extension_id,provider_id,task_id);
CREATE INDEX plugin_work_pending ON plugin_work_runs(kind,operation_id) WHERE result_json IS NULL AND operation_id IS NOT NULL;
CREATE INDEX plugin_work_children ON plugin_work_runs(parent_key) WHERE parent_key IS NOT NULL;

CREATE TABLE operation_state_children (
    journal_id TEXT PRIMARY KEY NOT NULL REFERENCES operation_journals(journal_id) ON DELETE CASCADE,
    parent_id TEXT NOT NULL REFERENCES operation_journals(journal_id),
    CHECK(journal_id<>parent_id)
) STRICT;
CREATE INDEX operation_state_children_parent ON operation_state_children(parent_id,journal_id);

CREATE INDEX execution_target_roots_step ON execution_target_job_roots(journal_id,step_id);

INSERT INTO "recovery_index_state" VALUES(1,0,1);


CREATE TABLE automation_catalog_state (
    singleton INTEGER PRIMARY KEY CHECK(singleton=1),
    revision INTEGER NOT NULL CHECK(revision BETWEEN 0 AND 9007199254740991),
    config_fingerprint TEXT CHECK(config_fingerprint IS NULL OR length(config_fingerprint)=16)) STRICT;

CREATE TABLE automation_run_days_state (
    singleton INTEGER PRIMARY KEY CHECK(singleton=1),
    local_day INTEGER NOT NULL CHECK(local_day BETWEEN 0 AND 3652058)) STRICT;

CREATE TABLE automation_mutations (
    operation_id TEXT PRIMARY KEY NOT NULL,
    catalog_revision INTEGER NOT NULL CHECK(catalog_revision BETWEEN 1 AND 9007199254740991),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE automation_assets (
    script_id TEXT NOT NULL CHECK(length(script_id)=36),
    asset_id TEXT NOT NULL CHECK(length(asset_id)=36),
    package_path TEXT NOT NULL CHECK(length(package_path) BETWEEN 1 AND 240),
    size_bytes INTEGER NOT NULL CHECK(size_bytes BETWEEN 0 AND 8388608),
    digest TEXT NOT NULL CHECK(length(digest)=64),
    PRIMARY KEY(script_id,asset_id)
) STRICT;
CREATE INDEX automation_assets_digest ON automation_assets(digest);
CREATE INDEX automation_assets_id ON automation_assets(asset_id);

INSERT INTO "automation_catalog_state" VALUES(1,0,NULL);

CREATE TABLE configuration_revisions (
    binding_id TEXT NOT NULL CHECK(length(binding_id)=36),
    resource_id TEXT NOT NULL CHECK(length(resource_id) BETWEEN 1 AND 120),
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9007199254740991),
    user_id TEXT NOT NULL CHECK(length(user_id)=36),
    automation_id TEXT NOT NULL CHECK(length(automation_id)=36),
    contract_revision INTEGER NOT NULL CHECK(contract_revision BETWEEN 1 AND 9007199254740991),
    contract_digest TEXT NOT NULL CHECK(length(contract_digest)=64),
    instance_key TEXT CHECK(instance_key IS NULL OR length(instance_key) BETWEEN 1 AND 256),
    requires_instance INTEGER NOT NULL CHECK(requires_instance IN (0,1)),
    manifest_path TEXT NOT NULL,
    manifest_digest TEXT NOT NULL CHECK(length(manifest_digest)=64),
    manifest_size INTEGER NOT NULL CHECK(manifest_size BETWEEN 1 AND 2097152),
    PRIMARY KEY(binding_id,resource_id,revision)) STRICT;

CREATE TABLE configuration_current (
    binding_id TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    revision INTEGER NOT NULL,
    PRIMARY KEY(binding_id,resource_id),
    FOREIGN KEY(binding_id,resource_id,revision) REFERENCES configuration_revisions(binding_id,resource_id,revision)) STRICT;

CREATE TABLE configuration_profiles (
    binding_id TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    user_id TEXT NOT NULL,
    script_id TEXT NOT NULL,
    relative_path TEXT NOT NULL UNIQUE COLLATE NOCASE,
    upstream_filename TEXT NOT NULL,
    fingerprint TEXT,
    previous_fingerprint TEXT,
    publication_id TEXT NOT NULL UNIQUE,
    tree_json TEXT NOT NULL,
    version_json TEXT NOT NULL,
    PRIMARY KEY(binding_id,resource_id)) STRICT;

CREATE TABLE configuration_revision_assets (
    binding_id TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    revision INTEGER NOT NULL,
    digest TEXT NOT NULL,
    PRIMARY KEY(binding_id,resource_id,revision,digest),
    FOREIGN KEY(binding_id,resource_id,revision) REFERENCES configuration_revisions(binding_id,resource_id,revision),
    FOREIGN KEY(digest) REFERENCES file_payload_catalog(digest) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE INDEX configuration_revision_assets_digest ON configuration_revision_assets(digest);

CREATE TABLE configuration_mutations (
    operation_id TEXT PRIMARY KEY NOT NULL,
    binding_id TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    revision INTEGER NOT NULL,
    has_changes INTEGER NOT NULL CHECK(has_changes IN (0,1)),
    source_request_digest TEXT CHECK(source_request_digest IS NULL OR length(source_request_digest)=64),
    FOREIGN KEY(binding_id,resource_id,revision) REFERENCES configuration_revisions(binding_id,resource_id,revision),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE configuration_batch_results (
    operation_id TEXT PRIMARY KEY NOT NULL,
    resource_count INTEGER NOT NULL CHECK(resource_count BETWEEN 1 AND 32),
    source_request_digest TEXT CHECK(source_request_digest IS NULL OR length(source_request_digest)=64),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE configuration_batch_items (
    operation_id TEXT NOT NULL,
    ordinal INTEGER NOT NULL CHECK(ordinal BETWEEN 0 AND 31),
    binding_id TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    revision INTEGER NOT NULL,
    has_changes INTEGER NOT NULL CHECK(has_changes IN (0,1)),
    PRIMARY KEY(operation_id,ordinal),
    UNIQUE(operation_id,binding_id,resource_id),
    FOREIGN KEY(binding_id,resource_id,revision) REFERENCES configuration_revisions(binding_id,resource_id,revision),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE configuration_edit_sessions (
    session_id TEXT PRIMARY KEY NOT NULL,
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9007199254740991),
    phase INTEGER NOT NULL CHECK(phase BETWEEN 0 AND 3),
    binding_id TEXT NOT NULL CHECK(length(binding_id)=36),
    expected_binding_revision INTEGER NOT NULL CHECK(expected_binding_revision BETWEEN 1 AND 9007199254740991),
    completion_operation_id TEXT UNIQUE,
    source_request_digest TEXT CHECK(source_request_digest IS NULL OR (length(source_request_digest)=64 AND source_request_digest NOT GLOB '*[^0-9a-f]*')),
    writer_gate INTEGER NOT NULL DEFAULT 0 CHECK(writer_gate IN (0,1)),
    CHECK((phase IN (0,1) AND completion_operation_id IS NULL) OR (phase IN (2,3) AND completion_operation_id IS NOT NULL)),
    FOREIGN KEY(completion_operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED,
    FOREIGN KEY(session_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE configuration_edit_resources (
    session_id TEXT NOT NULL REFERENCES configuration_edit_sessions(session_id),
    resource_id TEXT NOT NULL CHECK(length(resource_id) BETWEEN 1 AND 120),
    expected_revision INTEGER NOT NULL CHECK(expected_revision BETWEEN 0 AND 9007199254740990),
    contract_revision INTEGER NOT NULL CHECK(contract_revision BETWEEN 1 AND 9007199254740991),
    contract_digest TEXT NOT NULL CHECK(length(contract_digest)=64),
    instance_key TEXT CHECK(instance_key IS NULL OR length(instance_key) BETWEEN 1 AND 256),
    requires_instance INTEGER NOT NULL CHECK(requires_instance IN (0,1)),
    journal_id TEXT NOT NULL UNIQUE,
    plan_path TEXT NOT NULL,
    plan_digest TEXT NOT NULL CHECK(length(plan_digest)=64),
    PRIMARY KEY(session_id,resource_id),
    FOREIGN KEY(journal_id) REFERENCES operation_journals(journal_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE UNIQUE INDEX configuration_edit_one_open_binding ON configuration_edit_sessions(binding_id) WHERE phase IN (0,1);

CREATE TABLE configuration_run_sessions (
    session_id TEXT PRIMARY KEY NOT NULL,
    owner_operation_id TEXT NOT NULL,
    parent_journal_id TEXT NOT NULL,
    step_id TEXT NOT NULL CHECK(length(step_id) BETWEEN 1 AND 120),
    binding_id TEXT NOT NULL CHECK(length(binding_id)=36),
    expected_binding_revision INTEGER NOT NULL CHECK(expected_binding_revision BETWEEN 1 AND 9007199254740991),
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9007199254740991),
    phase INTEGER NOT NULL CHECK(phase IN (0,1,2,3)),
    writer_gate INTEGER NOT NULL DEFAULT 0 CHECK(writer_gate IN (0,1)),
    sync_ordinal INTEGER NOT NULL DEFAULT 0 CHECK(sync_ordinal BETWEEN 0 AND 9007199254740990),
    completion_operation_id TEXT,
    entered_running INTEGER NOT NULL DEFAULT 0 CHECK(entered_running IN (0,1)),
    closed_elapsed_milliseconds INTEGER CHECK(closed_elapsed_milliseconds BETWEEN 0 AND 922337203685477),
    primary_job_name TEXT CHECK(primary_job_name IS NULL OR length(primary_job_name)=50),
    invocation_ordinal INTEGER NOT NULL DEFAULT 1 CHECK(invocation_ordinal BETWEEN 1 AND 99),
    UNIQUE(parent_journal_id,step_id,invocation_ordinal),
    FOREIGN KEY(completion_operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED,
    FOREIGN KEY(parent_journal_id) REFERENCES operation_journals(journal_id) DEFERRABLE INITIALLY DEFERRED,
    FOREIGN KEY(owner_operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED,
    FOREIGN KEY(session_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE configuration_run_resources (
    session_id TEXT NOT NULL REFERENCES configuration_run_sessions(session_id),
    resource_id TEXT NOT NULL CHECK(length(resource_id) BETWEEN 1 AND 120),
    operation_id TEXT NOT NULL UNIQUE,
    journal_id TEXT NOT NULL UNIQUE,
    expected_revision INTEGER NOT NULL CHECK(expected_revision BETWEEN 1 AND 9007199254740990),
    current_revision INTEGER NOT NULL CHECK(current_revision BETWEEN 1 AND 9007199254740991),
    contract_revision INTEGER NOT NULL CHECK(contract_revision BETWEEN 1 AND 9007199254740991),
    contract_digest TEXT NOT NULL CHECK(length(contract_digest)=64),
    instance_key TEXT CHECK(instance_key IS NULL OR length(instance_key) BETWEEN 1 AND 256),
    requires_instance INTEGER NOT NULL CHECK(requires_instance IN (0,1)),
    plan_path TEXT NOT NULL,
    plan_digest TEXT NOT NULL CHECK(length(plan_digest)=64),
    PRIMARY KEY(session_id,resource_id),
    FOREIGN KEY(journal_id) REFERENCES operation_journals(journal_id) DEFERRABLE INITIALLY DEFERRED,
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE configuration_run_syncs (
    session_id TEXT NOT NULL REFERENCES configuration_run_sessions(session_id),
    ordinal INTEGER NOT NULL CHECK(ordinal BETWEEN 1 AND 9007199254740991),
    operation_id TEXT NOT NULL UNIQUE,
    elapsed_milliseconds INTEGER NOT NULL CHECK(elapsed_milliseconds BETWEEN 0 AND 922337203685477),
    PRIMARY KEY(session_id,ordinal),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE configuration_run_sync_items (
    operation_id TEXT NOT NULL,
    resource_id TEXT NOT NULL,
    previous_revision INTEGER NOT NULL CHECK(previous_revision>=1),
    current_revision INTEGER NOT NULL CHECK(current_revision>=previous_revision),
    reason_code TEXT NOT NULL CHECK(length(reason_code) BETWEEN 1 AND 80),
    PRIMARY KEY(operation_id,resource_id),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE attempt_receipts (
    attempt_id TEXT PRIMARY KEY NOT NULL CHECK(length(attempt_id)=36),
    run_id TEXT NOT NULL CHECK(length(run_id)=36),
    ordinal INTEGER NOT NULL CHECK(ordinal BETWEEN 1 AND 99),
    journal_id TEXT NOT NULL UNIQUE,
    operation_id TEXT NOT NULL,
    plan_digest TEXT NOT NULL CHECK(length(plan_digest)=64),
    source_receipt_digest TEXT NOT NULL CHECK(length(source_receipt_digest)=64),
    engine_outcome INTEGER NOT NULL CHECK(engine_outcome BETWEEN 0 AND 5),
    business_outcome INTEGER NOT NULL CHECK(business_outcome BETWEEN 0 AND 5),
    lifecycle_outcome INTEGER NOT NULL CHECK(lifecycle_outcome BETWEEN 2 AND 6),
    recovery_outcome INTEGER NOT NULL CHECK(recovery_outcome IN (0,2,3)),
    reason_code TEXT NOT NULL CHECK(length(reason_code) BETWEEN 1 AND 80),
    UNIQUE(run_id,ordinal),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED,
    FOREIGN KEY(journal_id) REFERENCES operation_journals(journal_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE history_dirty_attempts (
    attempt_id TEXT PRIMARY KEY NOT NULL REFERENCES attempt_receipts(attempt_id) ON DELETE CASCADE,
    run_id TEXT NOT NULL
) STRICT;
CREATE INDEX history_dirty_attempts_run ON history_dirty_attempts(run_id);
CREATE TRIGGER history_attempt_committed AFTER INSERT ON attempt_receipts BEGIN
    INSERT INTO history_dirty_attempts VALUES(new.attempt_id,new.run_id);
END;

CREATE TABLE record_assets (
    run_id TEXT NOT NULL REFERENCES run_records(run_id),
    digest TEXT NOT NULL,
    kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 2),
    PRIMARY KEY(run_id,digest,kind),
    FOREIGN KEY(digest) REFERENCES file_payload_catalog(digest) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE INDEX record_assets_digest ON record_assets(digest);

CREATE TABLE execution_log_catalog(
    attempt_id TEXT PRIMARY KEY NOT NULL REFERENCES attempt_receipts(attempt_id),
    run_id TEXT NOT NULL,
    journal_id TEXT NOT NULL UNIQUE,
    terminal_revision INTEGER NOT NULL CHECK(terminal_revision BETWEEN 0 AND 4095),
    terminal_sha256 TEXT NOT NULL,
    entry_count INTEGER NOT NULL CHECK(entry_count BETWEEN 0 AND 4096),
    FOREIGN KEY(journal_id) REFERENCES operation_journals(journal_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE INDEX execution_log_catalog_run ON execution_log_catalog(run_id,attempt_id);

CREATE TABLE "execution_log_entries"(
    attempt_id TEXT NOT NULL REFERENCES execution_log_catalog(attempt_id),
    position INTEGER NOT NULL CHECK(position BETWEEN 0 AND 4095),
    step_id TEXT NOT NULL,
    role INTEGER NOT NULL CHECK(role BETWEEN 0 AND 2),
    raw_relative_path TEXT NOT NULL,
    raw_size_bytes INTEGER NOT NULL CHECK(raw_size_bytes BETWEEN 1 AND 2097152),
    raw_sha256 TEXT NOT NULL,
    observed_bytes INTEGER NOT NULL CHECK(observed_bytes BETWEEN 0 AND 1099511627776),
    recorded_bytes INTEGER NOT NULL CHECK(recorded_bytes BETWEEN 0 AND 67108864),
    discarded_bytes INTEGER NOT NULL CHECK(discarded_bytes>=0 AND observed_bytes-discarded_bytes=recorded_bytes),
    is_complete INTEGER NOT NULL CHECK(is_complete IN (0,1)),
    part_count INTEGER NOT NULL CHECK(part_count BETWEEN 0 AND 4096),
    PRIMARY KEY(attempt_id,position),
    UNIQUE(attempt_id,step_id,role)) STRICT;

CREATE TABLE execution_image_catalog(
    attempt_id TEXT PRIMARY KEY NOT NULL REFERENCES attempt_receipts(attempt_id),
    run_id TEXT NOT NULL,
    journal_id TEXT NOT NULL UNIQUE,
    terminal_revision INTEGER NOT NULL CHECK(terminal_revision BETWEEN 1 AND 4096),
    terminal_sha256 TEXT NOT NULL CHECK(length(terminal_sha256)=64),
    entry_count INTEGER NOT NULL CHECK(entry_count BETWEEN 0 AND 4096),
    FOREIGN KEY(journal_id) REFERENCES operation_journals(journal_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE INDEX execution_image_catalog_run ON execution_image_catalog(run_id,attempt_id);

CREATE TABLE "execution_image_entries"(
    attempt_id TEXT NOT NULL REFERENCES execution_image_catalog(attempt_id),
    position INTEGER NOT NULL CHECK(position BETWEEN 0 AND 4095),
    step_id TEXT NOT NULL,
    capture_id TEXT NOT NULL CHECK(length(capture_id)=36),
    width INTEGER CHECK(width BETWEEN 1 AND 8192),
    height INTEGER CHECK(height BETWEEN 1 AND 8192 AND width*height<=33554432),
    outcome INTEGER NOT NULL CHECK(outcome IN (0,1)),
    reason_code TEXT NOT NULL,
    source_path TEXT NOT NULL,
    source_size INTEGER NOT NULL CHECK(source_size BETWEEN 1 AND 2097152),
    source_sha256 TEXT NOT NULL CHECK(length(source_sha256)=64),
    root_path TEXT,
    root_size INTEGER CHECK(root_size BETWEEN 1 AND 2097152),
    root_sha256 TEXT CHECK(length(root_sha256)=64),
    result_path TEXT NOT NULL,
    result_size INTEGER NOT NULL CHECK(result_size BETWEEN 1 AND 2097152),
    result_sha256 TEXT NOT NULL CHECK(length(result_sha256)=64),
    png_path TEXT,
    png_size INTEGER CHECK(png_size BETWEEN 57 AND 8388608),
    png_sha256 TEXT CHECK(length(png_sha256)=64),
    PRIMARY KEY(attempt_id,position),
    UNIQUE(attempt_id,capture_id),
    CHECK((width IS NULL)=(height IS NULL) AND (outcome<>0 OR width IS NOT NULL)),
    CHECK((root_path IS NULL)=(root_size IS NULL) AND (root_path IS NULL)=(root_sha256 IS NULL)),
    CHECK((png_path IS NULL)=(png_size IS NULL) AND (png_path IS NULL)=(png_sha256 IS NULL)),
    CHECK((outcome=0)=(png_path IS NOT NULL) AND (png_path IS NULL OR root_path IS NOT NULL))) STRICT;

CREATE INDEX execution_image_entries_png ON execution_image_entries(png_sha256,attempt_id) WHERE png_sha256 IS NOT NULL;

CREATE TABLE execution_image_asset_catalog(
    run_id TEXT PRIMARY KEY NOT NULL REFERENCES run_records(run_id),
    final_attempt_id TEXT NOT NULL REFERENCES attempt_receipts(attempt_id),
    family_sha256 TEXT NOT NULL CHECK(length(family_sha256)=64),
    image_count INTEGER NOT NULL CHECK(image_count BETWEEN 0 AND 405504)) STRICT;

CREATE TABLE extension_catalog_acceptances (
    format TEXT NOT NULL CHECK(format='nexus.store.catalog'),
    channel TEXT NOT NULL CHECK(channel IN ('stable','develop')),
    sequence INTEGER NOT NULL CHECK(sequence BETWEEN 1 AND 9007199254740991),
    generation_id TEXT NOT NULL CHECK(length(generation_id)=36),
    catalog_sha TEXT NOT NULL CHECK(length(catalog_sha)=64),
    key_id TEXT NOT NULL CHECK(length(key_id) BETWEEN 2 AND 80),
    pointer_sha TEXT NOT NULL CHECK(length(pointer_sha)=64),
    pointer_size INTEGER NOT NULL CHECK(pointer_size BETWEEN 1 AND 2097152),
    catalog_size INTEGER NOT NULL CHECK(catalog_size BETWEEN 1 AND 2097152),
    signature_sha TEXT NOT NULL CHECK(length(signature_sha)=64),
    signature_size INTEGER NOT NULL CHECK(signature_size BETWEEN 1 AND 2097152),
    first_operation_id TEXT NOT NULL UNIQUE,
    PRIMARY KEY(format,channel,sequence),
    UNIQUE(format,channel,generation_id),
    UNIQUE(format,channel,sequence,catalog_sha),
    FOREIGN KEY(first_operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE extension_catalog_heads (
    format TEXT NOT NULL CHECK(format='nexus.store.catalog'),
    channel TEXT NOT NULL CHECK(channel IN ('stable','develop')),
    sequence INTEGER NOT NULL CHECK(sequence BETWEEN 1 AND 9007199254740991),
    catalog_sha TEXT NOT NULL CHECK(length(catalog_sha)=64),
    PRIMARY KEY(format,channel),
    FOREIGN KEY(format,channel,sequence,catalog_sha)
        REFERENCES extension_catalog_acceptances(format,channel,sequence,catalog_sha)) STRICT;

CREATE TABLE extension_installation_revisions (
    extension_id TEXT NOT NULL CHECK(length(extension_id) BETWEEN 1 AND 80),
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9007199254740991),
    is_installed INTEGER NOT NULL CHECK(is_installed IN (0,1)),
    package_version TEXT NOT NULL CHECK(length(package_version) BETWEEN 1 AND 80),
    package_kind TEXT NOT NULL CHECK(package_kind IN ('managed-code','data-specialized')),
    archive_sha256 TEXT NOT NULL CHECK(length(archive_sha256)=64),
    manifest_sha256 TEXT NOT NULL CHECK(length(manifest_sha256)=64),
    journal_id TEXT NOT NULL UNIQUE,
    footprint_sha256 TEXT NOT NULL CHECK(length(footprint_sha256)=64),
    footprint_size INTEGER NOT NULL CHECK(footprint_size BETWEEN 1 AND 2097152),
    PRIMARY KEY(extension_id,revision),
    FOREIGN KEY(journal_id) REFERENCES operation_journals(journal_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE extension_installations (
    extension_id TEXT PRIMARY KEY NOT NULL CHECK(length(extension_id) BETWEEN 1 AND 80),
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9007199254740991),
    FOREIGN KEY(extension_id,revision) REFERENCES extension_installation_revisions(extension_id,revision)) STRICT;

CREATE TABLE extension_documents (
    extension_id TEXT NOT NULL CHECK(length(extension_id) BETWEEN 1 AND 80),
    name TEXT NOT NULL CHECK(length(name) BETWEEN 1 AND 80),
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9007199254740991),
    size_bytes INTEGER NOT NULL CHECK(size_bytes BETWEEN 1 AND 1048576),
    sha256 TEXT NOT NULL CHECK(length(sha256)=64),
    operation_id TEXT NOT NULL UNIQUE,
    PRIMARY KEY(extension_id,name),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE extension_document_commits (
    operation_id TEXT PRIMARY KEY NOT NULL,
    extension_id TEXT NOT NULL,
    name TEXT NOT NULL,
    revision INTEGER NOT NULL CHECK(revision BETWEEN 1 AND 9007199254740991),
    sha256 TEXT NOT NULL CHECK(length(sha256)=64),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE extension_images (
    extension_id TEXT NOT NULL CHECK(length(extension_id) BETWEEN 1 AND 80),
    image_id TEXT NOT NULL CHECK(length(image_id)=64),
    content_type TEXT NOT NULL CHECK(content_type IN ('image/png','image/jpeg','image/webp')),
    size_bytes INTEGER NOT NULL CHECK(size_bytes BETWEEN 1 AND 8388608),
    operation_id TEXT NOT NULL REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED,
    width INTEGER NOT NULL CHECK(width BETWEEN 1 AND 8192),
    height INTEGER NOT NULL CHECK(height BETWEEN 1 AND 8192),
    PRIMARY KEY(extension_id,image_id)) STRICT;

CREATE TABLE extension_file_publications (
    operation_id TEXT NOT NULL REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED,
    relative_path TEXT PRIMARY KEY NOT NULL,
    previous_sha256 TEXT CHECK(length(previous_sha256)=64),
    sha256 TEXT CHECK(length(sha256)=64),
    size_bytes INTEGER NOT NULL CHECK(size_bytes BETWEEN 0 AND 8388608),
    CHECK((sha256 IS NULL)=(size_bytes=0))) STRICT;

CREATE TABLE extension_image_references (
    extension_id TEXT NOT NULL,
    document_name TEXT NOT NULL,
    image_id TEXT NOT NULL,
    PRIMARY KEY(extension_id,document_name,image_id),
    FOREIGN KEY(extension_id,document_name) REFERENCES extension_documents(extension_id,name),
    FOREIGN KEY(extension_id,image_id) REFERENCES extension_images(extension_id,image_id)) STRICT;

CREATE TABLE "settings_snapshots" (
    revision INTEGER PRIMARY KEY NOT NULL CHECK(revision BETWEEN 0 AND 9007199254740991),
    auto_start INTEGER NOT NULL CHECK(auto_start IN (0,1)),
    desktop_mode INTEGER NOT NULL CHECK(desktop_mode BETWEEN 0 AND 1),
    minimize_to_tray INTEGER NOT NULL CHECK(minimize_to_tray IN (0,1)),
    open_desktop INTEGER NOT NULL CHECK(open_desktop IN (0,1)),
    web_port INTEGER NOT NULL CHECK(web_port=0 OR web_port BETWEEN 1024 AND 65535),
    remote_access INTEGER NOT NULL CHECK(remote_access IN (0,1)),
    mcp_enabled INTEGER NOT NULL CHECK(mcp_enabled IN (0,1)),
    mcp_write INTEGER NOT NULL CHECK(mcp_write IN (0,1)),
    mcp_port INTEGER NOT NULL CHECK(mcp_port BETWEEN 1024 AND 65535),
    config_repair INTEGER NOT NULL CHECK(config_repair IN (0,1)),
    retention_days INTEGER NOT NULL CHECK(retention_days BETWEEN 1 AND 180),
    log_level INTEGER NOT NULL CHECK(log_level BETWEEN 0 AND 4),
    locale INTEGER NOT NULL CHECK(locale BETWEEN 0 AND 1),
    proxy_mode INTEGER NOT NULL CHECK(proxy_mode BETWEEN 0 AND 2),
    proxy_url TEXT CHECK(proxy_url IS NULL OR length(proxy_url) BETWEEN 1 AND 2048),
    proxy_user TEXT NOT NULL CHECK(length(proxy_user)<=256),
    update_check INTEGER NOT NULL CHECK(update_check IN (0,1)),
    update_auto INTEGER NOT NULL CHECK(update_auto IN (0,1)),
    plugin_auto INTEGER NOT NULL CHECK(plugin_auto IN (0,1)),
    update_channel INTEGER NOT NULL CHECK(update_channel BETWEEN 0 AND 1),
    update_source TEXT CHECK(update_source IS NULL OR length(update_source) BETWEEN 1 AND 2048),
    plugin_source INTEGER NOT NULL CHECK(plugin_source BETWEEN 0 AND 1),
    retry_enabled INTEGER NOT NULL CHECK(retry_enabled IN (0,1)),
    retry_backoff_seconds INTEGER NOT NULL CHECK(retry_backoff_seconds BETWEEN 0 AND 86400)) STRICT;

CREATE TABLE settings_extensions (
    revision INTEGER NOT NULL REFERENCES settings_snapshots(revision),
    extension_id TEXT NOT NULL CHECK(length(extension_id) BETWEEN 1 AND 80),
    enabled INTEGER NOT NULL CHECK(enabled IN (0,1)),
    PRIMARY KEY(revision,extension_id)) STRICT;

CREATE TABLE settings_current (
    singleton INTEGER PRIMARY KEY NOT NULL CHECK(singleton=1),
    revision INTEGER NOT NULL REFERENCES settings_snapshots(revision),
    config_fingerprint TEXT CHECK(config_fingerprint IS NULL OR length(config_fingerprint)=16)) STRICT;

CREATE TABLE startup_registration_current (
    singleton INTEGER PRIMARY KEY CHECK(singleton=1),
    command_json BLOB,
    pending_json BLOB) STRICT;

CREATE TABLE trusted_update_feeds (
    format TEXT NOT NULL CHECK(format='nexus.update.feed'),
    channel TEXT NOT NULL CHECK(channel IN ('stable','prerelease')),
    sequence INTEGER NOT NULL CHECK(sequence BETWEEN 1 AND 9007199254740991),
    feed_sha256 TEXT NOT NULL CHECK(length(feed_sha256)=64),
    key_id TEXT NOT NULL CHECK(length(key_id) BETWEEN 2 AND 80),
    feed_size INTEGER NOT NULL CHECK(feed_size BETWEEN 1 AND 2097152),
    signature_sha256 TEXT NOT NULL CHECK(length(signature_sha256)=64),
    signature_size INTEGER NOT NULL CHECK(signature_size BETWEEN 1 AND 2097152),
    first_operation_id TEXT NOT NULL UNIQUE,
    PRIMARY KEY(format,channel,sequence),
    UNIQUE(format,channel,sequence,feed_sha256),
    FOREIGN KEY(first_operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE TABLE trusted_update_feed_heads (
    format TEXT NOT NULL CHECK(format='nexus.update.feed'),
    channel TEXT NOT NULL CHECK(channel IN ('stable','prerelease')),
    sequence INTEGER NOT NULL CHECK(sequence BETWEEN 1 AND 9007199254740991),
    feed_sha256 TEXT NOT NULL CHECK(length(feed_sha256)=64),
    PRIMARY KEY(format,channel),
    FOREIGN KEY(format,channel,sequence,feed_sha256)
        REFERENCES trusted_update_feeds(format,channel,sequence,feed_sha256)) STRICT;

CREATE TABLE maintenance_operations (
    operation_id TEXT PRIMARY KEY NOT NULL,
    plan_sha256 TEXT NOT NULL CHECK(length(plan_sha256)=64),
    plan_size INTEGER NOT NULL CHECK(plan_size BETWEEN 1 AND 2097152),
    source_sha256 TEXT NOT NULL CHECK(length(source_sha256)=64),
    source_size INTEGER NOT NULL CHECK(source_size BETWEEN 1 AND 2097152),
    state INTEGER NOT NULL CHECK(state BETWEEN 0 AND 4),
    handoff_id TEXT UNIQUE CHECK(handoff_id IS NULL OR length(handoff_id)=36),
    terminal_code TEXT CHECK(terminal_code IS NULL OR length(terminal_code) BETWEEN 1 AND 80),
    CHECK((state IN (0,3))=(handoff_id IS NULL)),
    CHECK((state IN (2,3,4))=(terminal_code IS NOT NULL)),
    CHECK(state<>3 OR terminal_code='cancelled-before-handoff'),
    FOREIGN KEY(operation_id) REFERENCES operations(operation_id) DEFERRABLE INITIALLY DEFERRED
) STRICT;

CREATE UNIQUE INDEX maintenance_single_active ON maintenance_operations((1)) WHERE state IN (0,1,4);

CREATE TABLE file_payload_catalog (
    digest TEXT PRIMARY KEY NOT NULL CHECK(length(digest) = 64),
    size_bytes INTEGER NOT NULL CHECK(size_bytes BETWEEN 0 AND 1073741824),
    relative_path TEXT NOT NULL UNIQUE) STRICT;

CREATE INDEX operations_parent_read ON operations(initial_journal_id,operation_kind);
CREATE INDEX operations_kind_read ON operations(operation_kind,initial_journal_id);
CREATE INDEX operations_accepted_read ON operations(status) WHERE status='accepted';
CREATE INDEX execution_start_retention_read ON operations(julianday(created_at),operation_id) WHERE operation_kind='execution.start';
CREATE INDEX account_run_records_ended_read ON account_run_records(ended_at_utc_ticks,run_id,user_id);
CREATE INDEX journals_unfinished_read ON operation_journals(journal_id) WHERE phase<>'committed';
CREATE INDEX journals_plan_read ON operation_journals(plan_path,plan_digest);
CREATE INDEX configuration_runs_owner_read ON configuration_run_sessions(owner_operation_id,parent_journal_id,step_id);
CREATE INDEX configuration_runs_parent_read ON configuration_run_sessions(parent_journal_id,step_id);
CREATE INDEX configuration_runs_active_read ON configuration_run_sessions(session_id,owner_operation_id) WHERE phase IN (0,1);
CREATE INDEX configuration_edits_active_read ON configuration_edit_sessions(session_id) WHERE phase IN (0,1);
CREATE INDEX file_effects_pending_read ON file_effects(journal_id) WHERE state='pending';
