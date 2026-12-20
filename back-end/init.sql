CREATE EXTENSION IF NOT EXISTS btree_gist;

-- GŁÓWNE TABELE (Zasoby)

CREATE TABLE services (
    id SERIAL PRIMARY KEY,
    name VARCHAR(100) NOT NULL,
    duration_minutes INT NOT NULL,
    price_gr INT NOT NULL,
    description TEXT
);

CREATE TABLE rooms (
    id SERIAL PRIMARY KEY,
    name VARCHAR(100) NOT NULL,
    description VARCHAR(255)
);

CREATE TABLE employees (
    id SERIAL PRIMARY KEY,
    name VARCHAR(100) NOT NULL,
    specialty VARCHAR(255),
    shift_start TIME,
    shift_end TIME,
    break_start TIME,
    break_end TIME
);

-- TABELE ASOCJACYJNE (Relacje i harmonogramy)

CREATE TABLE service_employees (
    service_id INT REFERENCES services(id),
    employee_id INT REFERENCES employees(id),
    PRIMARY KEY (service_id, employee_id)
);

CREATE TABLE service_rooms (
    service_id INT REFERENCES services(id),
    room_id INT REFERENCES rooms(id),
    PRIMARY KEY (service_id, room_id)
);

CREATE TABLE rooms_closures (
    room_id INT REFERENCES rooms(id),
    closed_date DATE NOT NULL,
    PRIMARY KEY (room_id, closed_date)
);

CREATE TABLE employee_work_days (
    employee_id INT REFERENCES employees(id),
    day_of_week INT NOT NULL,
    PRIMARY KEY (employee_id, day_of_week)
);

CREATE TABLE employee_off_days (
    employee_id INT REFERENCES employees(id),
    off_date DATE NOT NULL,
    PRIMARY KEY (employee_id, off_date)
);

-- KLIENCI

CREATE TABLE clients (
    id SERIAL PRIMARY KEY,
    name VARCHAR(100) NOT NULL,
    email VARCHAR(255) UNIQUE,
    phone VARCHAR(30),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT clients_contact_check CHECK (email IS NOT NULL OR phone IS NOT NULL)
);

-- KONTA UŻYTKOWNIKÓW (Logowanie)

CREATE TABLE users (
    id SERIAL PRIMARY KEY,
    email VARCHAR(255) NOT NULL UNIQUE,
    password_hash TEXT NOT NULL,
    role VARCHAR(20) NOT NULL
        CHECK (role IN ('client', 'reception', 'owner')),
    client_id INT UNIQUE REFERENCES clients(id),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    -- Klient musi mieć powiązaną kartotekę, a recepcja i właściciel nie mogą jej mieć
    CONSTRAINT users_client_role_check CHECK (
        (role = 'client' AND client_id IS NOT NULL)
        OR (role IN ('reception', 'owner') AND client_id IS NULL)
    )
);

-- REZERWACJE

CREATE TABLE reservations (
    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    service_id INT NOT NULL REFERENCES services(id),
    employee_id INT NOT NULL REFERENCES employees(id),
    room_id INT NOT NULL REFERENCES rooms(id),
    client_id INT NOT NULL REFERENCES clients(id),
    reservation_date DATE NOT NULL,
    start_time TIME NOT NULL,
    duration_minutes INT NOT NULL CHECK (duration_minutes > 0),
    time_range TSRANGE GENERATED ALWAYS AS (
        tsrange(
            reservation_date + start_time,
            reservation_date + start_time + make_interval(mins => duration_minutes)
        )
    ) STORED,
    price_gr INT NOT NULL CHECK (price_gr >= 0),
    discount_gr INT NOT NULL DEFAULT 0 CHECK (discount_gr >= 0 AND discount_gr <= price_gr),
    status VARCHAR(20) NOT NULL DEFAULT 'confirmed'
        CHECK (status IN ('confirmed', 'completed', 'cancelled', 'no_show')),
    source VARCHAR(20) NOT NULL DEFAULT 'web'
    CHECK (source IN ('web', 'reception', 'B', 'C', 'D')),
    external_ref VARCHAR(64),
    voucher_code VARCHAR(50),
    voucher_settlement VARCHAR(20)
        CHECK (voucher_settlement IS NULL OR voucher_settlement IN ('PENDING', 'SETTLED', 'REJECTED')),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    -- Idempotencja dla partnerów (dla rezerwacji z web i reception external_ref jest NULL)
    CONSTRAINT reservations_partner_ref_unique UNIQUE (source, external_ref),

    -- Blokada podwójnej rezerwacji masażysty w tym samym przedziale czasu
    CONSTRAINT no_employee_overlap EXCLUDE USING gist (
        employee_id WITH =,
        time_range WITH &&
    ) WHERE (status <> 'cancelled'),

    -- Blokada podwójnej rezerwacji gabinetu w tym samym przedziale czasu
    CONSTRAINT no_room_overlap EXCLUDE USING gist (
        room_id WITH =,
        time_range WITH &&
    ) WHERE (status <> 'cancelled')
);

-- DANE TESTOWE (Seeding)

-- Dodanie 3 usług
INSERT INTO services (name, duration_minutes, price_gr, description) VALUES
('Masaż relaksacyjny', 60, 18000, 'Klasyczny masaż zmniejszający napięcie mięśniowe.'),
('Masaż gorącymi kamieniami', 90, 26000, 'Głęboko relaksujący zabieg z użyciem rozgrzanych bazaltów.'),
('Masaż tajski', 120, 30000, 'Intensywny masaż łączący akupresurę z elementami jogi pasywnej.');

-- Dodanie 3 gabinetów
INSERT INTO rooms (name, description) VALUES
('Gabinet Zen', 'Jasny pokój z muzykoterapią'),
('Gabinet Lotos', 'Przyciemniany pokój, idealny do masaży kamieniami'),
('Gabinet Bambus', 'Duża mata na podłodze, drabinki pod sufitem');

-- Dodanie 2 masażystów z ich stałymi godzinami pracy
INSERT INTO employees (name, specialty, shift_start, shift_end, break_start, break_end) VALUES
('Anna Kowalska', 'Terapeutka SPA', '09:00:00', '17:00:00', '13:00:00', '13:30:00'),
('Jan Nowak', 'Fizjoterapeuta', '12:00:00', '20:00:00', '16:00:00', '16:30:00');

-- Relacje Usługa-Pracownik
INSERT INTO service_employees (service_id, employee_id) VALUES
(1, 1), (2, 1), -- Anna robi masaż relaksacyjny (1) i kamieniami (2)
(1, 2), (3, 2); -- Jan robi masaż relaksacyjny (1) i tajski (3)

-- Relacje Usługa-Gabinet
INSERT INTO service_rooms (service_id, room_id) VALUES
(1, 1), (1, 2), -- Relaksacyjny robiony jest w Zen i Lotosie
(2, 2),         -- Masaż kamieniamy robiony jest tylko w Lotosie
(3, 3);         -- Tajski robiony jest tylko w gabinecie Bambus

-- Ustalenie dni roboczych
INSERT INTO employee_work_days (employee_id, day_of_week) VALUES
(1, 1), (1, 2), (1, 3), (1, 4), (1, 5), -- Anna pracuje od poniedziałku do piątku
(2, 2), (2, 3), (2, 4), (2, 5), (2, 6); -- Jan pracuje od wtorku do soboty

-- Testowi klienci
INSERT INTO clients (name, email, phone) VALUES
('Katarzyna Wiśniewska', 'katarzyna.wisniewska@example.com', '+48 600 100 200'),
('Marek Zieliński', 'marek.zielinski@example.com', NULL),
('Ewa Dąbrowska', NULL, '+48 500 300 400');

-- Testowe konta do logowania (hasła zapisane jako skrót PBKDF2-SHA256)
-- Klient:     katarzyna.wisniewska@example.com / Klient123!
-- Recepcja:   recepcja@masumasu.pl             / Recepcja123!
-- Właściciel: wlasciciel@masumasu.pl           / Wlasciciel123!
INSERT INTO users (email, password_hash, role, client_id) VALUES
(
    'katarzyna.wisniewska@example.com',
    'pbkdf2-sha256$100000$QAN4p8eqDJIuCw7oh0B04A==$J9xoHWEIxTuuoyI6dkdcGpDPtEAGnkmuKhPc9fqe5Vs=',
    'client',
    1
),
(
    'recepcja@masumasu.pl',
    'pbkdf2-sha256$100000$BLXfBmC49pYPtyoUfkipRw==$9lnh6+GvpZuTlBbI2FY8rIKfHqK9wPRGfHgDAwilvEg=',
    'reception',
    NULL
),
(
    'wlasciciel@masumasu.pl',
    'pbkdf2-sha256$100000$jM72pZC3yPKchBdIssniFg==$KDBxgpUIiUcGIg7DfErYUhYnYyvW6cpbkdYggT9T8do=',
    'owner',
    NULL
);

-- Przykładowe rezerwacje
INSERT INTO reservations (
    service_id, employee_id, room_id, client_id,
    reservation_date, start_time, duration_minutes, price_gr, status, source
) VALUES
-- 1. Poniedziałek 14.12.2026, 10:00–11:00: Masaż relaksacyjny, Anna Kowalska, Gabinet Zen, Katarzyna Wiśniewska
(1, 1, 1, 1, '2026-12-14', '10:00:00', 60, 18000, 'confirmed', 'web'),

-- 2. Wtorek 15.12.2026, 14:00–15:30: Masaż gorącymi kamieniami, Anna Kowalska, Gabinet Lotos, Marek Zieliński
(2, 1, 2, 2, '2026-12-15', '14:00:00', 90, 26000, 'confirmed', 'reception'),

-- 3. Wtorek 15.12.2026, 17:00–19:00: Masaż tajski, Jan Nowak, Gabinet Bambus, Ewa Dąbrowska
(3, 2, 3, 3, '2026-12-15', '17:00:00', 120, 30000, 'confirmed', 'web');