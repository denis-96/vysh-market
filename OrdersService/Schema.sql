CREATE TABLE IF NOT EXISTS orders (
    id uuid PRIMARY KEY,
    user_id uuid NOT NULL,
    amount numeric(18, 2) NOT NULL CHECK (amount > 0),
    description text NOT NULL,
    status text NOT NULL CHECK (status IN ('NEW', 'FINISHED', 'CANCELLED')),
    failure_reason text,
    created_at timestamptz NOT NULL DEFAULT now(),
    CHECK ((status = 'CANCELLED') = (failure_reason IS NOT NULL))
);

CREATE INDEX IF NOT EXISTS orders_user_created_idx ON orders (user_id, created_at DESC, id);

CREATE TABLE IF NOT EXISTS outbox (
    id uuid PRIMARY KEY,
    sequence bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
    payload jsonb NOT NULL
);
