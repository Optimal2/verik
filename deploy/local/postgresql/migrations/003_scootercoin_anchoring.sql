SET LOCAL ROLE vdo_owner;

CREATE TABLE vdo.vdo_anchor_state (
    singleton boolean PRIMARY KEY DEFAULT true,
    register_network uuid NOT NULL UNIQUE,
    next_funding_transaction_id text NOT NULL,
    next_funding_output_index integer NOT NULL,
    CONSTRAINT vdo_anchor_state_singleton CHECK (singleton),
    CONSTRAINT vdo_anchor_state_txid_format CHECK (next_funding_transaction_id ~ '^[0-9a-f]{64}$'),
    CONSTRAINT vdo_anchor_state_output_nonnegative CHECK (next_funding_output_index >= 0)
);

CREATE TABLE vdo.vdo_anchor_batches (
    batch_id uuid PRIMARY KEY,
    register_network uuid NOT NULL,
    first_register_sequence bigint NOT NULL,
    last_register_sequence bigint NOT NULL,
    event_count integer NOT NULL,
    batch_root bytea NOT NULL,
    funding_transaction_id text NOT NULL,
    funding_output_index integer NOT NULL,
    transaction_id text,
    raw_transaction bytea,
    state text NOT NULL,
    block_hash text,
    block_height bigint,
    confirmation_depth integer NOT NULL DEFAULT 0,
    required_confirmation_depth integer NOT NULL,
    observed_tip_hash text,
    block_header jsonb,
    transaction_merkle_branch jsonb,
    transaction_merkle_index integer,
    created_at timestamp with time zone NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    CONSTRAINT vdo_anchor_batches_range_valid CHECK (
        first_register_sequence > 0 AND last_register_sequence >= first_register_sequence AND
        event_count > 0 AND event_count <= last_register_sequence - first_register_sequence + 1
    ),
    CONSTRAINT vdo_anchor_batches_root_length CHECK (octet_length(batch_root) = 32),
    CONSTRAINT vdo_anchor_batches_funding_txid_format CHECK (funding_transaction_id ~ '^[0-9a-f]{64}$'),
    CONSTRAINT vdo_anchor_batches_funding_output_nonnegative CHECK (funding_output_index >= 0),
    CONSTRAINT vdo_anchor_batches_txid_format CHECK (transaction_id IS NULL OR transaction_id ~ '^[0-9a-f]{64}$'),
    CONSTRAINT vdo_anchor_batches_raw_nonempty CHECK (raw_transaction IS NULL OR octet_length(raw_transaction) > 0),
    CONSTRAINT vdo_anchor_batches_transaction_together CHECK ((transaction_id IS NULL) = (raw_transaction IS NULL)),
    CONSTRAINT vdo_anchor_batches_state_valid CHECK (state IN ('planned', 'broadcast', 'pending', 'final', 'reorged', 'dropped')),
    CONSTRAINT vdo_anchor_batches_depth_valid CHECK (confirmation_depth >= 0 AND required_confirmation_depth > 0),
    CONSTRAINT vdo_anchor_batches_block_hash_format CHECK (block_hash IS NULL OR block_hash ~ '^[0-9a-f]{64}$'),
    CONSTRAINT vdo_anchor_batches_tip_hash_format CHECK (observed_tip_hash IS NULL OR observed_tip_hash ~ '^[0-9a-f]{64}$'),
    CONSTRAINT vdo_anchor_batches_final_shape CHECK (state <> 'final' OR (
        transaction_id IS NOT NULL AND raw_transaction IS NOT NULL AND block_hash IS NOT NULL AND
        block_height IS NOT NULL AND block_height >= 0 AND confirmation_depth >= required_confirmation_depth AND
        observed_tip_hash IS NOT NULL AND block_header IS NOT NULL AND transaction_merkle_branch IS NOT NULL AND
        transaction_merkle_index IS NOT NULL AND transaction_merkle_index >= 0
    )),
    CONSTRAINT vdo_anchor_batches_network_range_unique UNIQUE (register_network, first_register_sequence),
    CONSTRAINT vdo_anchor_batches_network_last_unique UNIQUE (register_network, last_register_sequence)
);

CREATE TABLE vdo.vdo_anchor_batch_events (
    batch_id uuid NOT NULL REFERENCES vdo.vdo_anchor_batches (batch_id),
    event_index integer NOT NULL,
    register_sequence bigint NOT NULL REFERENCES vdo.vdo_events (register_sequence),
    object_id uuid NOT NULL,
    event_sequence bigint NOT NULL,
    event_hash bytea NOT NULL,
    CONSTRAINT vdo_anchor_batch_events_pkey PRIMARY KEY (batch_id, event_index),
    CONSTRAINT vdo_anchor_batch_events_sequence_unique UNIQUE (register_sequence),
    CONSTRAINT vdo_anchor_batch_events_event_fk FOREIGN KEY (object_id, event_hash)
        REFERENCES vdo.vdo_events (object_id, event_hash),
    CONSTRAINT vdo_anchor_batch_events_batch_object_event_unique UNIQUE (batch_id, object_id, event_hash),
    CONSTRAINT vdo_anchor_batch_events_index_nonnegative CHECK (event_index >= 0),
    CONSTRAINT vdo_anchor_batch_events_hash_length CHECK (octet_length(event_hash) = 32)
);

CREATE TABLE vdo.vdo_anchor_receipts (
    batch_id uuid NOT NULL REFERENCES vdo.vdo_anchor_batches (batch_id),
    object_id uuid NOT NULL,
    event_hash bytea NOT NULL,
    canonical_receipt bytea NOT NULL,
    observed_at timestamp with time zone NOT NULL,
    CONSTRAINT vdo_anchor_receipts_pkey PRIMARY KEY (object_id, event_hash),
    CONSTRAINT vdo_anchor_receipts_event_fk FOREIGN KEY (object_id, event_hash)
        REFERENCES vdo.vdo_events (object_id, event_hash),
    CONSTRAINT vdo_anchor_receipts_batch_event_fk FOREIGN KEY (batch_id, object_id, event_hash)
        REFERENCES vdo.vdo_anchor_batch_events (batch_id, object_id, event_hash),
    CONSTRAINT vdo_anchor_receipts_nonempty CHECK (octet_length(canonical_receipt) > 0)
);

CREATE INDEX vdo_anchor_batches_state_idx ON vdo.vdo_anchor_batches (register_network, state, first_register_sequence);
CREATE INDEX vdo_anchor_receipts_batch_idx ON vdo.vdo_anchor_receipts (batch_id);

CREATE FUNCTION vdo.vdo_anchor_batch_update_guard()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog, vdo
AS $function$
BEGIN
    IF ROW(OLD.batch_id, OLD.register_network, OLD.first_register_sequence, OLD.last_register_sequence,
           OLD.event_count, OLD.batch_root, OLD.funding_transaction_id, OLD.funding_output_index,
           OLD.required_confirmation_depth, OLD.created_at)
       IS DISTINCT FROM
       ROW(NEW.batch_id, NEW.register_network, NEW.first_register_sequence, NEW.last_register_sequence,
           NEW.event_count, NEW.batch_root, NEW.funding_transaction_id, NEW.funding_output_index,
           NEW.required_confirmation_depth, NEW.created_at) THEN
        RAISE EXCEPTION 'policy_denied: anchor batch identity, range, root and funding are immutable'
            USING ERRCODE = 'VDO08';
    END IF;
    IF OLD.transaction_id IS NOT NULL AND
       ROW(OLD.transaction_id, OLD.raw_transaction) IS DISTINCT FROM ROW(NEW.transaction_id, NEW.raw_transaction) THEN
        RAISE EXCEPTION 'policy_denied: a persisted anchor transaction cannot be replaced'
            USING ERRCODE = 'VDO08';
    END IF;
    IF OLD.state = 'final' AND NEW.state NOT IN ('final', 'reorged', 'dropped') THEN
        RAISE EXCEPTION 'policy_denied: a final anchor batch must observe reorg or drop before rebroadcast'
            USING ERRCODE = 'VDO08';
    END IF;
    RETURN NEW;
END
$function$;

CREATE TRIGGER vdo_anchor_batches_update_guard
BEFORE UPDATE ON vdo.vdo_anchor_batches
FOR EACH ROW EXECUTE FUNCTION vdo.vdo_anchor_batch_update_guard();

CREATE TRIGGER vdo_anchor_batch_events_append_only
BEFORE UPDATE OR DELETE ON vdo.vdo_anchor_batch_events
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();
CREATE TRIGGER vdo_anchor_batch_events_no_truncate
BEFORE TRUNCATE ON vdo.vdo_anchor_batch_events
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();
CREATE TRIGGER vdo_anchor_batches_no_delete
BEFORE DELETE ON vdo.vdo_anchor_batches
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();
CREATE TRIGGER vdo_anchor_batches_no_truncate
BEFORE TRUNCATE ON vdo.vdo_anchor_batches
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();
CREATE TRIGGER vdo_anchor_state_no_delete
BEFORE DELETE ON vdo.vdo_anchor_state
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();
CREATE TRIGGER vdo_anchor_state_no_truncate
BEFORE TRUNCATE ON vdo.vdo_anchor_state
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();
CREATE TRIGGER vdo_anchor_receipts_no_delete
BEFORE DELETE ON vdo.vdo_anchor_receipts
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();
CREATE TRIGGER vdo_anchor_receipts_no_truncate
BEFORE TRUNCATE ON vdo.vdo_anchor_receipts
FOR EACH STATEMENT EXECUTE FUNCTION vdo.vdo_reject_mutation();

REVOKE ALL ON vdo.vdo_anchor_state, vdo.vdo_anchor_batches, vdo.vdo_anchor_batch_events, vdo.vdo_anchor_receipts FROM PUBLIC;
GRANT SELECT ON vdo.vdo_anchor_state, vdo.vdo_anchor_batches, vdo.vdo_anchor_batch_events, vdo.vdo_anchor_receipts TO vdo_app;
GRANT INSERT ON vdo.vdo_anchor_state, vdo.vdo_anchor_batches, vdo.vdo_anchor_batch_events, vdo.vdo_anchor_receipts TO vdo_app;
GRANT UPDATE ON vdo.vdo_anchor_state, vdo.vdo_anchor_batches, vdo.vdo_anchor_receipts TO vdo_app;
