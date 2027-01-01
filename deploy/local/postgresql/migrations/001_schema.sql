DO $bootstrap$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'vdo_owner') THEN
        CREATE ROLE vdo_owner NOLOGIN;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = 'vdo_app') THEN
        CREATE ROLE vdo_app NOLOGIN;
    END IF;
    EXECUTE format(
        'GRANT CONNECT ON DATABASE %I TO vdo_owner, vdo_app', current_database());
    EXECUTE format(
        'GRANT CREATE ON DATABASE %I TO vdo_owner', current_database());
END
$bootstrap$;

ALTER TABLE public.schema_migrations OWNER TO vdo_owner;
SET LOCAL ROLE vdo_owner;

CREATE SCHEMA vdo AUTHORIZATION vdo_owner;

CREATE TABLE vdo.vdo_objects (
    object_id uuid PRIMARY KEY,
    object_hash bytea NOT NULL UNIQUE,
    canonical_object bytea NOT NULL,
    register_network uuid NOT NULL,
    head_sequence bigint NOT NULL,
    head_event_hash bytea NOT NULL,
    owner_key_id text NOT NULL,
    state text NOT NULL,
    created_at timestamp with time zone NOT NULL,
    CONSTRAINT vdo_objects_network_object_unique UNIQUE (register_network, object_id),
    CONSTRAINT vdo_objects_hash_length CHECK (octet_length(object_hash) = 32),
    CONSTRAINT vdo_objects_head_hash_length CHECK (octet_length(head_event_hash) = 32),
    CONSTRAINT vdo_objects_head_sequence_nonnegative CHECK (head_sequence >= 0),
    CONSTRAINT vdo_objects_owner_nonempty CHECK (length(owner_key_id) > 0),
    CONSTRAINT vdo_objects_state_valid CHECK (state IN ('active', 'revoked')),
    CONSTRAINT vdo_objects_canonical_nonempty CHECK (octet_length(canonical_object) > 0)
);

CREATE TABLE vdo.vdo_events (
    register_sequence bigint PRIMARY KEY,
    object_id uuid NOT NULL,
    sequence bigint NOT NULL,
    event_hash bytea NOT NULL UNIQUE,
    previous_hash bytea,
    operation text NOT NULL,
    canonical_event bytea NOT NULL,
    recorded_at timestamp with time zone NOT NULL DEFAULT transaction_timestamp(),
    CONSTRAINT vdo_events_object_fk FOREIGN KEY (object_id)
        REFERENCES vdo.vdo_objects (object_id),
    CONSTRAINT vdo_events_object_sequence_unique UNIQUE (object_id, sequence),
    CONSTRAINT vdo_events_object_event_hash_unique UNIQUE (object_id, event_hash),
    CONSTRAINT vdo_events_previous_fk FOREIGN KEY (object_id, previous_hash)
        REFERENCES vdo.vdo_events (object_id, event_hash)
        DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT vdo_events_register_sequence_nonnegative CHECK (register_sequence >= 0),
    CONSTRAINT vdo_events_sequence_nonnegative CHECK (sequence >= 0),
    CONSTRAINT vdo_events_hash_length CHECK (octet_length(event_hash) = 32),
    CONSTRAINT vdo_events_previous_hash_length CHECK (
        previous_hash IS NULL OR octet_length(previous_hash) = 32
    ),
    CONSTRAINT vdo_events_operation_valid CHECK (operation IN ('issue', 'transfer', 'revoke')),
    CONSTRAINT vdo_events_issue_shape CHECK (
        (operation = 'issue' AND sequence = 0 AND previous_hash IS NULL)
        OR (operation <> 'issue' AND sequence > 0 AND previous_hash IS NOT NULL)
    ),
    CONSTRAINT vdo_events_canonical_nonempty CHECK (octet_length(canonical_event) > 0)
);

ALTER TABLE vdo.vdo_objects
    ADD CONSTRAINT vdo_objects_head_fk FOREIGN KEY (object_id, head_event_hash)
    REFERENCES vdo.vdo_events (object_id, event_hash)
    DEFERRABLE INITIALLY DEFERRED;

CREATE TABLE vdo.vdo_idempotency (
    idempotency_key text PRIMARY KEY,
    request_hash bytea NOT NULL,
    operation text NOT NULL,
    object_id uuid NOT NULL,
    result_event_hash bytea NOT NULL,
    created_at timestamp with time zone NOT NULL DEFAULT transaction_timestamp(),
    CONSTRAINT vdo_idempotency_request_hash_length CHECK (octet_length(request_hash) = 32),
    CONSTRAINT vdo_idempotency_key_nonempty CHECK (length(idempotency_key) > 0),
    CONSTRAINT vdo_idempotency_operation_valid CHECK (operation IN ('issue', 'transfer', 'revoke')),
    CONSTRAINT vdo_idempotency_result_fk FOREIGN KEY (object_id, result_event_hash)
        REFERENCES vdo.vdo_events (object_id, event_hash)
        DEFERRABLE INITIALLY DEFERRED
);

CREATE TABLE vdo.vdo_receipts (
    object_id uuid NOT NULL,
    event_hash bytea NOT NULL,
    status text NOT NULL,
    canonical_receipt bytea NOT NULL,
    observed_at timestamp with time zone NOT NULL,
    CONSTRAINT vdo_receipts_pkey PRIMARY KEY (object_id, event_hash),
    CONSTRAINT vdo_receipts_event_fk FOREIGN KEY (object_id, event_hash)
        REFERENCES vdo.vdo_events (object_id, event_hash),
    CONSTRAINT vdo_receipts_status_valid CHECK (status IN ('pending', 'final', 'reorged')),
    CONSTRAINT vdo_receipts_canonical_nonempty CHECK (octet_length(canonical_receipt) > 0)
);

CREATE TABLE vdo.vdo_replay_state (
    singleton boolean PRIMARY KEY DEFAULT true,
    next_register_sequence bigint NOT NULL,
    CONSTRAINT vdo_replay_state_singleton CHECK (singleton),
    CONSTRAINT vdo_replay_state_next_nonnegative CHECK (next_register_sequence >= 0)
);

INSERT INTO vdo.vdo_replay_state (singleton, next_register_sequence)
VALUES (true, 1);

CREATE INDEX vdo_events_object_sequence_idx
    ON vdo.vdo_events (object_id, sequence);
CREATE INDEX vdo_events_event_hash_idx
    ON vdo.vdo_events (event_hash);
CREATE INDEX vdo_events_register_sequence_idx
    ON vdo.vdo_events (register_sequence);
CREATE INDEX vdo_idempotency_key_idx
    ON vdo.vdo_idempotency (idempotency_key);

CREATE FUNCTION vdo.vdo_reject_mutation()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog, vdo
AS $function$
BEGIN
    RAISE EXCEPTION 'policy_denied: % is not permitted on an append-only table', TG_OP
        USING ERRCODE = 'VDO08';
END
$function$;

CREATE TRIGGER vdo_events_append_only
BEFORE UPDATE OR DELETE ON vdo.vdo_events
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

CREATE TRIGGER vdo_events_no_truncate
BEFORE TRUNCATE ON vdo.vdo_events
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

CREATE TRIGGER vdo_idempotency_append_only
BEFORE UPDATE OR DELETE ON vdo.vdo_idempotency
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

CREATE TRIGGER vdo_idempotency_no_truncate
BEFORE TRUNCATE ON vdo.vdo_idempotency
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

CREATE TRIGGER vdo_receipts_append_only
BEFORE UPDATE OR DELETE ON vdo.vdo_receipts
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

CREATE TRIGGER vdo_receipts_no_truncate
BEFORE TRUNCATE ON vdo.vdo_receipts
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

CREATE TRIGGER vdo_objects_no_delete
BEFORE DELETE ON vdo.vdo_objects
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

CREATE TRIGGER vdo_objects_no_truncate
BEFORE TRUNCATE ON vdo.vdo_objects
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

CREATE FUNCTION vdo.vdo_check_event_insert()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog, vdo
AS $function$
DECLARE
    current_head_sequence bigint;
    current_head_hash bytea;
BEGIN
    IF NEW.operation = 'issue' THEN
        IF NEW.sequence <> 0 OR NEW.previous_hash IS NOT NULL THEN
            RAISE EXCEPTION 'invalid_event: issue must have sequence 0 and no previous hash'
                USING ERRCODE = 'VDO01';
        END IF;
        PERFORM 1
            FROM vdo.vdo_objects AS o
            WHERE o.object_id = NEW.object_id
              AND o.head_sequence = 0
              AND o.head_event_hash = NEW.event_hash
              AND NOT EXISTS (
                  SELECT 1 FROM vdo.vdo_events AS e WHERE e.object_id = NEW.object_id
              );
        IF NOT FOUND THEN
            RAISE EXCEPTION 'invalid_event: issue object and initial head must match'
                USING ERRCODE = 'VDO01';
        END IF;
        RETURN NEW;
    END IF;

    SELECT o.head_sequence, o.head_event_hash
        INTO current_head_sequence, current_head_hash
        FROM vdo.vdo_objects AS o
        WHERE o.object_id = NEW.object_id
        FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'not_found: object does not exist' USING ERRCODE = 'VDO03';
    END IF;
    IF NEW.sequence <> current_head_sequence + 1 THEN
        RAISE EXCEPTION 'invalid_event: sequence must be previous + 1'
            USING ERRCODE = 'VDO01';
    END IF;
    IF NEW.previous_hash IS DISTINCT FROM current_head_hash THEN
        RAISE EXCEPTION 'invalid_event: previous_hash must equal the stored previous event hash'
            USING ERRCODE = 'VDO01';
    END IF;
    RETURN NEW;
END
$function$;

CREATE TRIGGER vdo_events_chain_before_insert
BEFORE INSERT ON vdo.vdo_events
FOR EACH ROW EXECUTE FUNCTION vdo.vdo_check_event_insert();

CREATE FUNCTION vdo.vdo_check_event_head_at_commit()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog, vdo
AS $function$
BEGIN
    PERFORM 1
        FROM vdo.vdo_objects AS o
        WHERE o.object_id = NEW.object_id
          AND o.head_sequence = NEW.sequence
          AND o.head_event_hash = NEW.event_hash;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'invalid_event: appended event must become the object head in the same transaction'
            USING ERRCODE = 'VDO01';
    END IF;
    RETURN NULL;
END
$function$;

CREATE CONSTRAINT TRIGGER vdo_events_head_at_commit
AFTER INSERT ON vdo.vdo_events
DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION vdo.vdo_check_event_head_at_commit();

CREATE FUNCTION vdo.vdo_check_head_update()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog, vdo
AS $function$
DECLARE
    appended_operation text;
BEGIN
    IF ROW(OLD.object_id, OLD.object_hash, OLD.canonical_object,
           OLD.register_network, OLD.created_at)
       IS DISTINCT FROM
       ROW(NEW.object_id, NEW.object_hash, NEW.canonical_object,
           NEW.register_network, NEW.created_at) THEN
        RAISE EXCEPTION 'policy_denied: immutable object columns cannot be changed'
            USING ERRCODE = 'VDO08';
    END IF;
    IF OLD.state = 'revoked' THEN
        RAISE EXCEPTION 'revoked: a revoked object cannot move its head'
            USING ERRCODE = 'VDO04';
    END IF;
    IF NEW.head_sequence <> OLD.head_sequence + 1 THEN
        RAISE EXCEPTION 'invalid_event: head must move exactly one sequence forward'
            USING ERRCODE = 'VDO01';
    END IF;

    SELECT e.operation INTO appended_operation
        FROM vdo.vdo_events AS e
        WHERE e.object_id = NEW.object_id
          AND e.sequence = NEW.head_sequence
          AND e.event_hash = NEW.head_event_hash
          AND e.previous_hash = OLD.head_event_hash;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'invalid_event: new head must be the event appended after the old head'
            USING ERRCODE = 'VDO01';
    END IF;
    IF (appended_operation = 'revoke' AND NEW.state <> 'revoked')
       OR (appended_operation = 'transfer' AND NEW.state <> 'active') THEN
        RAISE EXCEPTION 'invalid_event: head state does not match the appended operation'
            USING ERRCODE = 'VDO01';
    END IF;
    IF length(NEW.owner_key_id) = 0 THEN
        RAISE EXCEPTION 'invalid_event: owner_key_id cannot be empty'
            USING ERRCODE = 'VDO01';
    END IF;
    RETURN NEW;
END
$function$;

CREATE TRIGGER vdo_objects_head_update
BEFORE UPDATE ON vdo.vdo_objects
FOR EACH ROW EXECUTE FUNCTION vdo.vdo_check_head_update();

REVOKE ALL ON SCHEMA vdo FROM PUBLIC;
REVOKE ALL ON ALL TABLES IN SCHEMA vdo FROM PUBLIC;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA vdo FROM PUBLIC;
GRANT USAGE ON SCHEMA vdo TO vdo_app;
GRANT SELECT ON vdo.vdo_objects, vdo.vdo_events, vdo.vdo_idempotency, vdo.vdo_receipts
    TO vdo_app;
