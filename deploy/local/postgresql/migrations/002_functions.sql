SET LOCAL ROLE vdo_owner;

CREATE FUNCTION vdo.vdo_issue(
    p_idempotency_key text,
    p_request_hash bytea,
    p_object_id uuid,
    p_object_hash bytea,
    p_canonical_object bytea,
    p_register_network uuid,
    p_owner_key_id text,
    p_created_at timestamp with time zone,
    p_event_hash bytea,
    p_canonical_event bytea,
    p_canonical_receipt bytea,
    p_observed_at timestamp with time zone
)
RETURNS TABLE (
    register_sequence bigint,
    sequence bigint,
    event_hash bytea,
    status text,
    canonical_receipt bytea,
    replayed boolean
)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, vdo
AS $function$
DECLARE
    existing_request_hash bytea;
    allocated_position bigint;
BEGIN
    IF current_setting('transaction_isolation') <> 'serializable' THEN
        RAISE EXCEPTION 'invalid_event: all writes require a SERIALIZABLE transaction'
            USING ERRCODE = 'VDO01';
    END IF;

    PERFORM pg_catalog.pg_advisory_xact_lock(514550482539857920);

    SELECT i.request_hash INTO existing_request_hash
        FROM vdo.vdo_idempotency AS i
        WHERE i.idempotency_key = p_idempotency_key;
    IF FOUND THEN
        IF existing_request_hash IS DISTINCT FROM p_request_hash THEN
            RAISE EXCEPTION 'idempotency_conflict: the key is bound to another request hash'
                USING ERRCODE = 'VDO07';
        END IF;
        RETURN QUERY
            SELECT e.register_sequence, e.sequence, e.event_hash,
                   r.status, r.canonical_receipt, true
            FROM vdo.vdo_idempotency AS i
            JOIN vdo.vdo_events AS e
              ON e.object_id = i.object_id AND e.event_hash = i.result_event_hash
            JOIN vdo.vdo_receipts AS r
              ON r.object_id = e.object_id AND r.event_hash = e.event_hash
            WHERE i.idempotency_key = p_idempotency_key;
        RETURN;
    END IF;

    IF p_idempotency_key IS NULL OR length(p_idempotency_key) = 0
       OR p_request_hash IS NULL OR octet_length(p_request_hash) <> 32
       OR p_object_hash IS NULL OR octet_length(p_object_hash) <> 32
       OR p_event_hash IS NULL OR octet_length(p_event_hash) <> 32
       OR p_canonical_object IS NULL OR octet_length(p_canonical_object) = 0
       OR p_canonical_event IS NULL OR octet_length(p_canonical_event) = 0
       OR p_canonical_receipt IS NULL OR octet_length(p_canonical_receipt) = 0
       OR p_owner_key_id IS NULL OR length(p_owner_key_id) = 0
       OR p_created_at IS NULL OR p_observed_at IS NULL THEN
        RAISE EXCEPTION 'invalid_event: required issue fields are missing or malformed'
            USING ERRCODE = 'VDO01';
    END IF;

    PERFORM 1 FROM vdo.vdo_objects AS o
        WHERE o.object_id = p_object_id OR o.object_hash = p_object_hash;
    IF FOUND THEN
        RAISE EXCEPTION 'already_exists: object_id or object_hash already exists'
            USING ERRCODE = 'VDO02';
    END IF;
    PERFORM 1 FROM vdo.vdo_events AS e WHERE e.event_hash = p_event_hash;
    IF FOUND THEN
        RAISE EXCEPTION 'already_exists: event_hash already exists'
            USING ERRCODE = 'VDO02';
    END IF;

    UPDATE vdo.vdo_replay_state AS s
        SET next_register_sequence = s.next_register_sequence + 1
        WHERE s.singleton
        RETURNING s.next_register_sequence - 1 INTO allocated_position;

    INSERT INTO vdo.vdo_objects (
        object_id, object_hash, canonical_object, register_network,
        head_sequence, head_event_hash, owner_key_id, state, created_at
    ) VALUES (
        p_object_id, p_object_hash, p_canonical_object, p_register_network,
        0, p_event_hash, p_owner_key_id, 'active', p_created_at
    );

    INSERT INTO vdo.vdo_events (
        register_sequence, object_id, sequence, event_hash, previous_hash,
        operation, canonical_event
    ) VALUES (
        allocated_position, p_object_id, 0, p_event_hash, NULL,
        'issue', p_canonical_event
    );

    INSERT INTO vdo.vdo_idempotency (
        idempotency_key, request_hash, operation, object_id, result_event_hash
    ) VALUES (
        p_idempotency_key, p_request_hash, 'issue', p_object_id, p_event_hash
    );

    INSERT INTO vdo.vdo_receipts (
        object_id, event_hash, status, canonical_receipt, observed_at
    ) VALUES (
        p_object_id, p_event_hash, 'final', p_canonical_receipt, p_observed_at
    );

    RETURN QUERY
        SELECT allocated_position, 0::bigint, p_event_hash,
               'final'::text, p_canonical_receipt, false;
END
$function$;

CREATE FUNCTION vdo.vdo_append_event(
    p_idempotency_key text,
    p_request_hash bytea,
    p_operation text,
    p_object_id uuid,
    p_sequence bigint,
    p_event_hash bytea,
    p_previous_hash bytea,
    p_expected_previous_hash bytea,
    p_canonical_event bytea,
    p_owner_key_id text,
    p_canonical_receipt bytea,
    p_observed_at timestamp with time zone
)
RETURNS TABLE (
    register_sequence bigint,
    sequence bigint,
    event_hash bytea,
    status text,
    canonical_receipt bytea,
    replayed boolean
)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, vdo
AS $function$
DECLARE
    existing_request_hash bytea;
    current_head_sequence bigint;
    current_head_hash bytea;
    current_state text;
    allocated_position bigint;
    affected_rows integer;
BEGIN
    IF current_setting('transaction_isolation') <> 'serializable' THEN
        RAISE EXCEPTION 'invalid_event: all writes require a SERIALIZABLE transaction'
            USING ERRCODE = 'VDO01';
    END IF;

    PERFORM pg_catalog.pg_advisory_xact_lock(514550482539857920);

    SELECT i.request_hash INTO existing_request_hash
        FROM vdo.vdo_idempotency AS i
        WHERE i.idempotency_key = p_idempotency_key;
    IF FOUND THEN
        IF existing_request_hash IS DISTINCT FROM p_request_hash THEN
            RAISE EXCEPTION 'idempotency_conflict: the key is bound to another request hash'
                USING ERRCODE = 'VDO07';
        END IF;
        RETURN QUERY
            SELECT e.register_sequence, e.sequence, e.event_hash,
                   r.status, r.canonical_receipt, true
            FROM vdo.vdo_idempotency AS i
            JOIN vdo.vdo_events AS e
              ON e.object_id = i.object_id AND e.event_hash = i.result_event_hash
            JOIN vdo.vdo_receipts AS r
              ON r.object_id = e.object_id AND r.event_hash = e.event_hash
            WHERE i.idempotency_key = p_idempotency_key;
        RETURN;
    END IF;

    IF p_operation NOT IN ('transfer', 'revoke') THEN
        RAISE EXCEPTION 'invalid_event: append operation must be transfer or revoke'
            USING ERRCODE = 'VDO01';
    END IF;
    IF p_idempotency_key IS NULL OR length(p_idempotency_key) = 0
       OR p_request_hash IS NULL OR octet_length(p_request_hash) <> 32
       OR p_event_hash IS NULL OR octet_length(p_event_hash) <> 32
       OR p_previous_hash IS NULL OR octet_length(p_previous_hash) <> 32
       OR p_expected_previous_hash IS NULL OR octet_length(p_expected_previous_hash) <> 32
       OR p_canonical_event IS NULL OR octet_length(p_canonical_event) = 0
       OR p_canonical_receipt IS NULL OR octet_length(p_canonical_receipt) = 0
       OR p_owner_key_id IS NULL OR length(p_owner_key_id) = 0
       OR p_observed_at IS NULL THEN
        RAISE EXCEPTION 'invalid_event: required append fields are missing or malformed'
            USING ERRCODE = 'VDO01';
    END IF;
    PERFORM 1 FROM vdo.vdo_events AS e WHERE e.event_hash = p_event_hash;
    IF FOUND THEN
        RAISE EXCEPTION 'already_exists: event_hash already exists'
            USING ERRCODE = 'VDO02';
    END IF;

    SELECT o.head_sequence, o.head_event_hash, o.state
        INTO current_head_sequence, current_head_hash, current_state
        FROM vdo.vdo_objects AS o
        WHERE o.object_id = p_object_id
        FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'not_found: object does not exist' USING ERRCODE = 'VDO03';
    END IF;
    IF current_state = 'revoked' THEN
        RAISE EXCEPTION 'revoked: a revoked object accepts no more events'
            USING ERRCODE = 'VDO04';
    END IF;
    IF p_expected_previous_hash IS DISTINCT FROM current_head_hash THEN
        IF p_operation = 'transfer' THEN
            RAISE EXCEPTION 'conflicting_transfer: expected head is no longer current'
                USING ERRCODE = 'VDO06';
        ELSE
            RAISE EXCEPTION 'stale_head: expected head is no longer current'
                USING ERRCODE = 'VDO05';
        END IF;
    END IF;
    IF p_sequence <> current_head_sequence + 1 THEN
        RAISE EXCEPTION 'invalid_event: sequence must be previous + 1'
            USING ERRCODE = 'VDO01';
    END IF;
    IF p_previous_hash IS DISTINCT FROM current_head_hash THEN
        RAISE EXCEPTION 'invalid_event: previous_hash must equal the stored previous event hash'
            USING ERRCODE = 'VDO01';
    END IF;

    UPDATE vdo.vdo_replay_state AS s
        SET next_register_sequence = s.next_register_sequence + 1
        WHERE s.singleton
        RETURNING s.next_register_sequence - 1 INTO allocated_position;

    INSERT INTO vdo.vdo_events (
        register_sequence, object_id, sequence, event_hash, previous_hash,
        operation, canonical_event
    ) VALUES (
        allocated_position, p_object_id, p_sequence, p_event_hash, p_previous_hash,
        p_operation, p_canonical_event
    );

    UPDATE vdo.vdo_objects AS o
        SET head_sequence = p_sequence,
            head_event_hash = p_event_hash,
            owner_key_id = p_owner_key_id,
            state = CASE WHEN p_operation = 'revoke' THEN 'revoked' ELSE 'active' END
        WHERE o.object_id = p_object_id
          AND o.head_sequence = current_head_sequence
          AND o.head_event_hash = current_head_hash;
    GET DIAGNOSTICS affected_rows = ROW_COUNT;
    IF affected_rows <> 1 THEN
        IF p_operation = 'transfer' THEN
            RAISE EXCEPTION 'conflicting_transfer: conditional head update matched no row'
                USING ERRCODE = 'VDO06';
        ELSE
            RAISE EXCEPTION 'stale_head: conditional head update matched no row'
                USING ERRCODE = 'VDO05';
        END IF;
    END IF;

    INSERT INTO vdo.vdo_idempotency (
        idempotency_key, request_hash, operation, object_id, result_event_hash
    ) VALUES (
        p_idempotency_key, p_request_hash, p_operation, p_object_id, p_event_hash
    );

    INSERT INTO vdo.vdo_receipts (
        object_id, event_hash, status, canonical_receipt, observed_at
    ) VALUES (
        p_object_id, p_event_hash, 'final', p_canonical_receipt, p_observed_at
    );

    RETURN QUERY
        SELECT allocated_position, p_sequence, p_event_hash,
               'final'::text, p_canonical_receipt, false;
END
$function$;

CREATE FUNCTION vdo.vdo_get_idempotent_result(
    p_idempotency_key text,
    p_request_hash bytea
)
RETURNS TABLE (
    register_sequence bigint,
    sequence bigint,
    event_hash bytea,
    status text,
    canonical_receipt bytea,
    replayed boolean
)
LANGUAGE plpgsql
STABLE
SET search_path = pg_catalog, vdo
AS $function$
DECLARE
    stored_request_hash bytea;
BEGIN
    SELECT i.request_hash INTO stored_request_hash
        FROM vdo.vdo_idempotency AS i
        WHERE i.idempotency_key = p_idempotency_key;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'not_found: idempotency key does not exist' USING ERRCODE = 'VDO03';
    END IF;
    IF stored_request_hash IS DISTINCT FROM p_request_hash THEN
        RAISE EXCEPTION 'idempotency_conflict: the key is bound to another request hash'
            USING ERRCODE = 'VDO07';
    END IF;

    RETURN QUERY
        SELECT e.register_sequence, e.sequence, e.event_hash,
               r.status, r.canonical_receipt, true
        FROM vdo.vdo_idempotency AS i
        JOIN vdo.vdo_events AS e
          ON e.object_id = i.object_id AND e.event_hash = i.result_event_hash
        JOIN vdo.vdo_receipts AS r
          ON r.object_id = e.object_id AND r.event_hash = e.event_hash
        WHERE i.idempotency_key = p_idempotency_key;
END
$function$;

CREATE FUNCTION vdo.vdo_replay(
    p_after_cursor bigint,
    p_limit integer
)
RETURNS TABLE (
    register_sequence bigint,
    object_id uuid,
    sequence bigint,
    event_hash bytea,
    previous_hash bytea,
    operation text,
    canonical_event bytea,
    recorded_at timestamp with time zone
)
LANGUAGE sql
STABLE
SET search_path = pg_catalog, vdo
AS $function$
    SELECT e.register_sequence, e.object_id, e.sequence, e.event_hash,
           e.previous_hash, e.operation, e.canonical_event, e.recorded_at
    FROM vdo.vdo_events AS e
    WHERE p_after_cursor >= 0
      AND p_limit BETWEEN 1 AND 1000
      AND e.register_sequence > p_after_cursor
    ORDER BY e.register_sequence
    LIMIT p_limit;
$function$;

REVOKE ALL ON ALL FUNCTIONS IN SCHEMA vdo FROM PUBLIC;
GRANT EXECUTE ON FUNCTION vdo.vdo_issue(
    text, bytea, uuid, bytea, bytea, uuid, text, timestamp with time zone,
    bytea, bytea, bytea, timestamp with time zone
) TO vdo_app;
GRANT EXECUTE ON FUNCTION vdo.vdo_append_event(
    text, bytea, text, uuid, bigint, bytea, bytea, bytea, bytea, text, bytea,
    timestamp with time zone
) TO vdo_app;
GRANT EXECUTE ON FUNCTION vdo.vdo_get_idempotent_result(text, bytea) TO vdo_app;
GRANT EXECUTE ON FUNCTION vdo.vdo_replay(bigint, integer) TO vdo_app;
