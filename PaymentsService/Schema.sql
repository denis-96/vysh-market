CREATE TABLE IF NOT EXISTS accounts (
    user_id uuid PRIMARY KEY,
    balance numeric(18, 2) NOT NULL DEFAULT 0 CHECK (balance >= 0)
);

CREATE TABLE IF NOT EXISTS inbox (
    order_id uuid PRIMARY KEY,
    user_id uuid NOT NULL,
    amount numeric(18, 2) NOT NULL CHECK (amount > 0),
    sequence bigint GENERATED ALWAYS AS IDENTITY,
    processed_at timestamptz
);

CREATE INDEX IF NOT EXISTS inbox_pending_idx ON inbox (sequence) WHERE processed_at IS NULL;

CREATE TABLE IF NOT EXISTS outbox (
    id uuid PRIMARY KEY,
    sequence bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
    payload jsonb NOT NULL
);
