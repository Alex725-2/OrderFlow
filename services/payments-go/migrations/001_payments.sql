CREATE TABLE payments.payment (
    payment_id uuid PRIMARY KEY,
    order_id uuid NOT NULL UNIQUE,
    correlation_id uuid NOT NULL,
    request_message_id uuid,
    amount_minor bigint CHECK (amount_minor > 0),
    currency text CHECK (currency = 'USD'),
    scenario text CHECK (scenario IN ('normal','transient_failure','terminal_failure','retry_exhausted')),
    state text NOT NULL CHECK (state IN ('pending','retry_scheduled','succeeded','declined','retry_exhausted','voided','reversed')),
    version integer NOT NULL CHECK (version >= 0),
    attempts integer NOT NULL CHECK (attempts >= 0),
    reason text NOT NULL,
    compensation text NOT NULL CHECK (compensation IN ('','Voided','Reversed','AlreadyTerminal')),
    updated_at timestamptz NOT NULL,
    next_attempt_at timestamptz,
    deadline timestamptz,
    CHECK ((amount_minor IS NULL) = (currency IS NULL)),
    CHECK ((scenario IS NULL) = (amount_minor IS NULL)),
    CHECK ((next_attempt_at IS NOT NULL) = (state IN ('pending','retry_scheduled'))),
    CHECK ((request_message_id IS NULL) = (amount_minor IS NULL))
);
CREATE INDEX payment_due ON payments.payment (next_attempt_at, payment_id)
    WHERE next_attempt_at IS NOT NULL;

CREATE TABLE payments.inbox (
    message_id uuid PRIMARY KEY,
    fingerprint bytea NOT NULL,
    received_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE payments.attempt (
    payment_id uuid NOT NULL REFERENCES payments.payment,
    attempt_no integer NOT NULL CHECK (attempt_no > 0),
    occurred_at timestamptz NOT NULL,
    outcome text NOT NULL,
    reason text NOT NULL,
    PRIMARY KEY (payment_id, attempt_no)
);

CREATE TABLE payments.compensation (
    payment_id uuid PRIMARY KEY REFERENCES payments.payment,
    command_id uuid NOT NULL,
    occurred_at timestamptz NOT NULL,
    outcome text NOT NULL CHECK (outcome IN ('Voided', 'Reversed', 'AlreadyTerminal'))
);

CREATE TABLE payments.event (
    message_id uuid PRIMARY KEY,
    payment_id uuid NOT NULL REFERENCES payments.payment,
    version integer NOT NULL CHECK (version > 0),
    payload jsonb NOT NULL,
    UNIQUE (payment_id, version)
);

CREATE TABLE payments.outbox (
    message_id uuid PRIMARY KEY REFERENCES payments.event,
    next_send_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    send_attempts integer NOT NULL DEFAULT 0 CHECK (send_attempts >= 0),
    sent_at timestamptz
);
CREATE INDEX outbox_due ON payments.outbox (next_send_at, message_id)
    WHERE sent_at IS NULL;

GRANT SELECT, INSERT, UPDATE ON payments.payment, payments.outbox TO orderflow_payments_app;
GRANT SELECT, INSERT ON payments.inbox, payments.attempt, payments.compensation, payments.event TO orderflow_payments_app;
