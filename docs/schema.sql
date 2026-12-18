CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE TABLE idempotency_records (
        id uuid NOT NULL,
        key character varying(128) NOT NULL,
        request_hash character varying(64) NOT NULL,
        status character varying(32) NOT NULL,
        order_id uuid,
        response_status_code integer,
        response_body text,
        created_at timestamp with time zone NOT NULL,
        completed_at timestamp with time zone,
        CONSTRAINT "PK_idempotency_records" PRIMARY KEY (id)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE TABLE orders (
        id uuid NOT NULL,
        customer_id character varying(100) NOT NULL,
        shipping_address character varying(500) NOT NULL,
        status character varying(32) NOT NULL,
        total_amount numeric(18,2) NOT NULL,
        idempotency_key character varying(128),
        version integer NOT NULL,
        created_at timestamp with time zone NOT NULL,
        updated_at timestamp with time zone NOT NULL,
        CONSTRAINT "PK_orders" PRIMARY KEY (id)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE TABLE products (
        id uuid NOT NULL,
        name character varying(200) NOT NULL,
        stock_quantity integer NOT NULL,
        price numeric(18,2) NOT NULL,
        created_at timestamp with time zone NOT NULL,
        updated_at timestamp with time zone NOT NULL,
        CONSTRAINT "PK_products" PRIMARY KEY (id),
        CONSTRAINT ck_products_price_non_negative CHECK (price >= 0),
        CONSTRAINT ck_products_stock_non_negative CHECK (stock_quantity >= 0)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE TABLE order_items (
        id uuid NOT NULL,
        order_id uuid NOT NULL,
        product_id uuid NOT NULL,
        product_name character varying(200) NOT NULL,
        quantity integer NOT NULL,
        unit_price numeric(18,2) NOT NULL,
        line_total numeric(18,2) NOT NULL,
        CONSTRAINT "PK_order_items" PRIMARY KEY (id),
        CONSTRAINT ck_order_items_quantity_positive CHECK (quantity > 0),
        CONSTRAINT "FK_order_items_orders_order_id" FOREIGN KEY (order_id) REFERENCES orders (id) ON DELETE CASCADE,
        CONSTRAINT "FK_order_items_products_product_id" FOREIGN KEY (product_id) REFERENCES products (id) ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE UNIQUE INDEX ux_idempotency_records_key ON idempotency_records (key);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE INDEX "IX_order_items_product_id" ON order_items (product_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE UNIQUE INDEX ux_order_items_order_product ON order_items (order_id, product_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE INDEX ix_orders_created_at ON orders (created_at);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE INDEX ix_orders_customer_id ON orders (customer_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE INDEX ix_orders_status ON orders (status);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    CREATE INDEX ix_orders_status_created_at ON orders (status, created_at);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261218084750_InitialCreate') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261218084750_InitialCreate', '10.0.16');
    END IF;
END $EF$;
COMMIT;

