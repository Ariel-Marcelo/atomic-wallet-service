# Atomic Wallet Service — Idempotency & Concurrency Control in .NET 8

[![CI](https://github.com/Ariel-Marcelo/atomic-wallet-service/actions/workflows/ci.yml/badge.svg)](https://github.com/Ariel-Marcelo/atomic-wallet-service/actions/workflows/ci.yml)

Servicio transaccional de billetera digital y transferencias financieras construido con **.NET 8**, diseñado para garantizar **consistencia fuerte**, **ejecución exactamente una vez (*exactly-once semantics* a nivel de negocio)** y **alta concurrencia sin bloqueos pesimistas**.

Este proyecto está inspirado en patrones estándar de la industria financiera y pasarelas de pago (como el draft *IETF `Idempotency-Key` HTTP Header* y arquitecturas de Stripe/Adyen) para resolver dos problemas críticos en sistemas distribuidos bancarios:
1. **Peticiones duplicadas** por reintentos de red, *timeouts* o doble clic del cliente (**Idempotencia Atómica**).
2. **Condiciones de carrera (*Race Conditions*)** y **Sobregiros (*Double-Spending*)** cuando múltiples hilos operan sobre la misma cuenta simultáneamente (**Control de Concurrencia Optimista + Resiliencia con Backoff Exponencial y Jitter**).

---

## Tabla de Contenidos

- [Arquitectura y Patrones Clave](#arquitectura-y-patrones-clave)
- [Flujo Visual: Petición Duplicada vs. Petición Concurrente](#flujo-visual-petición-duplicada-vs-petición-concurrente)
  - [Escenario A: Petición Duplicada (Idempotencia)](#escenario-a-petición-duplicada-idempotencia)
  - [Escenario B: Peticiones Concurrentes Distintas (Control Optimista)](#escenario-b-peticiones-concurrentes-distintas-control-optimista)
- [Decisión Arquitectónica: Bloqueo Optimista vs. Bloqueo Pesimista](#decisión-arquitectónica-bloqueo-optimista-vs-bloqueo-pesimista)
- [Modelo de Datos](#modelo-de-datos)
- [Matriz de Respuestas HTTP (Semántica de Idempotencia)](#matriz-de-respuestas-http-semántica-de-idempotencia)
- [Alcance y Limitaciones](#alcance-y-limitaciones)
- [Stack Tecnológico](#stack-tecnológico)
- [Ejecución y Pruebas de Estrés](#ejecución-y-pruebas-de-estrés)

---

## Arquitectura y Patrones Clave

### 1. Idempotencia Atómica (*First-Write-Wins Lock*)
En lugar del antipatrón `SELECT` y luego `INSERT` (vulnerable a condiciones de carrera *TOCTOU - Time-Of-Check to Time-Of-Use*), el servicio utiliza una operación atómica de reclamación de llave:
- Al recibir el header `Idempotency-Key`, se intenta insertar directamente un registro con estado `InProgress`, un hash `SHA-256` del payload (`RequestHash`) y una ventana de expiración de bloqueo (`LockedUntil`).
- La restricción `UNIQUE` de la base de datos (o `SET key NX EX` en entornos con caché distribuida Redis) garantiza que **solo un hilo** pueda reclamar la llave, sin ventana de carrera.
- La actualización del registro de idempotencia a `Completed` (junto con el `ResponsePayload` serializado y el `StatusCode`) ocurre **dentro de la misma transacción ACID** que debita/acredita las cuentas y registra el asiento contable (*Ledger*).

### 2. Control de Concurrencia Optimista (*OCC*) con Reintentos Inteligentes
- La tabla `Accounts` incorpora un token de versión de fila (`RowVersion` en SQL Server / `xmin` en PostgreSQL).
- Al confirmar una transferencia, Entity Framework Core ejecuta:
  ```sql
  UPDATE Accounts
  SET Balance = @NewBalance, UpdatedAt = @Now
  WHERE Id = @AccountId AND RowVersion = @ExpectedRowVersion;
  ```
- Si otro hilo modificó el saldo milisegundos antes, la consulta afecta a `0` filas y lanza `DbUpdateConcurrencyException`.
- Una política de resiliencia (**Polly v8**) captura la excepción, limpia el `ChangeTracker`, **recarga el saldo fresco**, **revalida las reglas de negocio** (ej. fondos suficientes) y reintenta aplicando **Exponential Backoff + Decorrelated Jitter** para evitar tormentas de colisiones.

### 3. Contabilidad de Doble Entrada Inmutable (*Double-Entry Ledger*)
- Ningún cambio de saldo ocurre de forma aislada. Cada transferencia genera asientos inmutables (`Debit` y `Credit`) en `LedgerEntries` dentro de la misma unidad de trabajo, garantizando trazabilidad y auditoría financiera completa.

---

## Flujo Visual: Petición Duplicada vs. Petición Concurrente

Es fundamental distinguir entre **dos peticiones que representan la misma intención de negocio** (duplicadas, misma `Idempotency-Key`) y **dos operaciones distintas que compiten por el mismo recurso** (concurrentes, diferente `Idempotency-Key` sobre la misma cuenta).

### Escenario A: Petición Duplicada (Idempotencia)
> **Caso de uso:** La app móvil envía una transferencia de `$100.00` con `Idempotency-Key: K-100`. Debido a latencia en la red móvil, el cliente o gateway reintenta exactamente la misma petición `50 ms` después, y una tercera vez `2 s` después.

```mermaid
sequenceDiagram
    autonumber
    participant C1 as Cliente (Intento 1)
    participant C2 as Cliente (Reintento +50ms)
    participant API as Wallet API (.NET 8)
    participant DB as Base de Datos (ACID)

    Note over C1,DB: Misma llave: Idempotency-Key = "K-100" | Payload: Transferir $100 (Cuenta A -> B)

    C1->>API: POST /transfers (Key: K-100)
    API->>DB: INSERT IdempotencyRecords (Key='K-100', Status='InProgress', Hash='a8f5...')
    DB-->>API: OK (1 row inserted - Lock adquirido)

    par Procesamiento de Transferencia (Intento 1)
        API->>DB: BEGIN TRANSACTION
        API->>DB: SELECT Account A & Account B (RowVersion = v1)
    and Llega Petición B duplicada 50 ms después
        C2->>API: POST /transfers (Key: K-100)
        API->>DB: INSERT IdempotencyRecords (Key='K-100', Status='InProgress')
        DB-->>API: Error: Unique Constraint Violation (Key 'K-100' ya existe)
        API->>DB: SELECT Status, RequestHash, ResponsePayload FROM IdempotencyRecords WHERE Key='K-100'
        DB-->>API: Status = 'InProgress', Hash coincide
        API-->>C2: 409 Conflict ("Esta transferencia ya está en proceso")
    end

    API->>DB: UPDATE Accounts (Balance, RowVersion = v2) + INSERT LedgerEntries
    API->>DB: UPDATE IdempotencyRecords SET Status='Completed', StatusCode=201, ResponsePayload='{...}'
    API->>DB: COMMIT TRANSACTION
    API-->>C1: 201 Created (Payload Original: TxId #9001)

    Note over C2,DB: Reintento tardío (+2 segundos) tras pérdida de conexión inicial
    C2->>API: POST /transfers (Key: K-100)
    API->>DB: INSERT IdempotencyRecords (Key='K-100') -> Unique Constraint Violation
    API->>DB: SELECT Status, RequestHash, StatusCode, ResponsePayload FROM IdempotencyRecords
    DB-->>API: Status = 'Completed', StatusCode = 201, ResponsePayload = '{TxId: #9001}'
    Note right of API: NO toca las cuentas ni el Ledger
    API-->>C2: 201 Created + Idempotent-Replayed: true (ResponsePayload original)
```

---

### Escenario B: Peticiones Concurrentes Distintas (Control Optimista)
> **Caso de uso:** Una cuenta empresarial (`Cuenta A`, saldo `$1,000.00`) recibe simultáneamente dos cobros legítimos y **distintos**:
> - **Hilo 1 (`Key: K-201`):** Pago de nómina por `$300.00`.
> - **Hilo 2 (`Key: K-202`):** Pago a proveedor por `$200.00`.
> Ambos son operaciones válidas y **ambos deben procesarse** sin perder actualizaciones (*Lost Update Problem*) para que el saldo final sea exactamente `$500.00`.

```mermaid
sequenceDiagram
    autonumber
    participant T1 as Hilo 1 (Key: K-201, -$300)
    participant T2 as Hilo 2 (Key: K-202, -$200)
    participant DB as Tabla Accounts (Optimistic Lock)

    Note over T1,DB: Estado Inicial Cuenta A: Balance = $1,000 | RowVersion = v1

    T1->>DB: INSERT IdempotencyRecord (Key='K-201', InProgress) -> OK
    T2->>DB: INSERT IdempotencyRecord (Key='K-202', InProgress) -> OK

    T1->>DB: SELECT Account A -> Balance: $1,000, RowVersion: v1
    T2->>DB: SELECT Account A -> Balance: $1,000, RowVersion: v1

    Note over T1,T2: Ambos hilos calculan en memoria sobre RowVersion = v1
    Note left of T1: Nuevo saldo = $1,000 - $300 = $700
    Note right of T2: Nuevo saldo = $1,000 - $200 = $800

    T1->>DB: UPDATE Accounts SET Balance = $700 WHERE Id = A AND RowVersion = v1
    DB-->>T1: 1 row affected (RowVersion cambia automáticamente a v2) + COMMIT
    Note left of T1: Hilo 1 GANA -> 201 Created

    T2->>DB: UPDATE Accounts SET Balance = $800 WHERE Id = A AND RowVersion = v1
    DB-->>T2: 0 rows affected! (RowVersion actual es v2 != v1)
    Note right of T2: EF Core lanza DbUpdateConcurrencyException

    rect rgb(255, 244, 229)
        Note over T2,DB: Política Polly Retry: Exponential Backoff + Jitter (ej. espera 35ms)
        T2->>T2: Limpiar ChangeTracker de EF Core
        T2->>DB: SELECT Account A (Recarga estado fresco) -> Balance: $700, RowVersion: v2
        T2->>T2: Revalidar reglas de negocio ($700 >= $200 -> OK, Nuevo saldo = $500)
        T2->>DB: UPDATE Accounts SET Balance = $500 WHERE Id = A AND RowVersion = v2
        DB-->>T2: 1 row affected (RowVersion cambia a v3) + COMMIT
    end

    Note right of T2: Hilo 2 ÉXITO en Reintento #1 -> 201 Created
    Note over T1,DB: Estado Final Consistente: Balance = $500 | RowVersion = v3
```

---

## Decisión Arquitectónica: Bloqueo Optimista vs. Bloqueo Pesimista

En sistemas transaccionales bancarios existen dos estrategias principales para serializar mutaciones de saldo en cuentas. Este proyecto implementa **Bloqueo Optimista (`rowversion` / `xmin`)** sobre **Bloqueo Pesimista (`SELECT ... FOR UPDATE` / `UPDLOCK`)** por las siguientes razones de ingeniería:

| Criterio | Bloqueo Optimista (`rowversion` / `xmin`) | Bloqueo Pesimista (`SELECT ... FOR UPDATE`) |
| :--- | :--- | :--- |
| **Mecanismo** | No bloquea filas al leer. Verifica al hacer `UPDATE` que la versión (`RowVersion`) no haya cambiado desde la lectura. | Adquiere un bloqueo exclusivo (`X` / `U` lock) en el motor de BD desde el `SELECT` hasta el `COMMIT`/`ROLLBACK`. |
| **Riesgo de Deadlocks** | **Muy bajo.** Al no retener locks exclusivos durante las lecturas ni la lógica de negocio, reduce drásticamente las ventanas de interbloqueo en transferencias cruzadas (`Cuenta A -> B` y `Cuenta B -> A` simultáneas). | **Alto** si las cuentas no se bloquean en un orden determinista estricto (ej. ordenar `AccountId` ascendente antes del `SELECT FOR UPDATE`). |
| **Throughput y Escalabilidad** | **Muy Alto.** Las conexiones no quedan esperando en cola de locks en el motor SQL; el pool de hilos de .NET y las conexiones de BD se liberan rápido. | **Menor bajo carga.** Los hilos bloqueados retienen conexiones activas del pool, pudiendo causar *Connection Pool Starvation* si una transacción tarda. |
| **Comportamiento ante Colisión** | Falla rápido (`0 rows affected`) y se recupera en milisegundos mediante *Exponential Backoff + Jitter*. | Encola las peticiones dentro del motor de base de datos hasta que venza el `lock_timeout`. |
| **Escenario Ideal en Banca** | **Cuentas retail, billeteras P2P y cuentas corporativas estándar**, donde la probabilidad de que dos transacciones golpeen la misma cuenta en el mismo milisegundo es baja a moderada. | **Cuentas "calientes" (*Hot Accounts*)** de altísima contención (ej. cuenta concentradora de un gran comercio con miles de cobros por segundo), o mediante particionamiento de saldos (*Sharded Counters* / *Append-Only Ledger*). |

> **Nota sobre Deadlocks:** Las cuentas se cargan ordenadas por `AccountId` y no se retienen locks de escritura durante las lecturas bajo `READ COMMITTED`. Aunque esto reduce fuertemente la probabilidad de interbloqueos en transferencias cruzadas (`A -> B` y `B -> A` concurrentes, cubierto en la suite de pruebas), el orden exacto de adquisición de locks exclusivos durante `SaveChangesAsync` depende de cómo EF Core y SQL Server ejecutan los `UPDATE` en el motor.

---

## Modelo de Datos

> **Nota de esquema:** Las relaciones entre tablas se mantienen mediante índices (`IX` / `UK`) en la migración inicial sin restricciones `FOREIGN KEY` físicas configuradas en `WalletDbContext`.

```mermaid
erDiagram
    ACCOUNTS ||--o{ LEDGER_ENTRIES : "registra movimientos"
    TRANSFERS ||--|{ LEDGER_ENTRIES : "genera doble partida"
    IDEMPOTENCY_RECORDS ||--o| TRANSFERS : "garantiza unicidad"

    ACCOUNTS {
        uniqueidentifier Id PK
        nvarchar AccountNumber UK "nvarchar(30)"
        nvarchar OwnerName "nvarchar(150)"
        decimal Balance "decimal(18,4) - Nunca float"
        nvarchar Currency "nvarchar(3) - ISO 4217 (USD, EUR, PEN)"
        rowversion RowVersion "Concurrency Token nativo de SQL Server"
        datetime2 UpdatedAt
    }

    IDEMPOTENCY_RECORDS {
        nvarchar IdempotencyKey PK "nvarchar(100) - Header Idempotency-Key"
        nvarchar RequestHash "nvarchar(64) - SHA-256 del payload normalizado"
        nvarchar Status "nvarchar(20) - InProgress | Completed"
        int StatusCode "Código HTTP original (201)"
        nvarchar ResponsePayload "nvarchar(max) - JSON exacto de la respuesta original"
        datetime2 CreatedAt
        datetime2 LockedUntil "TTL para recuperar locks huérfanos por crash"
        datetime2 CompletedAt
    }

    TRANSFERS {
        uniqueidentifier Id PK
        nvarchar IdempotencyKey UK "nvarchar(100) - Índice único (defensa en profundidad)"
        uniqueidentifier SourceAccountId
        uniqueidentifier DestinationAccountId
        decimal Amount "decimal(18,4)"
        nvarchar Currency "nvarchar(3) - ISO 4217"
        nvarchar Reference "nvarchar(250)"
        datetime2 CreatedAt
    }

    LEDGER_ENTRIES {
        uniqueidentifier Id PK
        uniqueidentifier TransferId "Indexado (IX_LedgerEntries_TransferId)"
        uniqueidentifier AccountId "Indexado (IX_LedgerEntries_AccountId)"
        nvarchar EntryType "nvarchar(10) - Debit (-Monto) | Credit (+Monto)"
        decimal Amount "decimal(18,4)"
        decimal BalanceAfter "decimal(18,4) - Snapshot auditable del saldo resultante"
        datetime2 CreatedAt
    }
```

---

## Matriz de Respuestas HTTP (Semántica de Idempotencia)

El servicio implementa una validación estricta del ciclo de vida de la llave de idempotencia para cubrir los casos borde principales:

| Estado de `IdempotencyKey` | Condición Adicional | Respuesta HTTP | Acción del Sistema |
| :--- | :--- | :--- | :--- |
| **Inválida / Ausente** | Header vacío, >100 chars o formato inválido; o payload inválido (>4 decimales, `Reference` faltante, moneda inválida) | `400 Bad Request` | Rechaza la petición en el endpoint antes de adquirir lock o tocar la base de datos. |
| **No existe** | Payload válido | `201 Created` | Inserta llave en `InProgress`, ejecuta transferencia, guarda respuesta (`StatusCode = 201`) y cambia a `Completed` en la misma transacción. |
| **Existe (`InProgress`)** | `LockedUntil >= UTCNow` y mismo `RequestHash` | `409 Conflict` | Indica al cliente que la operación original sigue en vuelo (`IDEMPOTENCY_CONFLICT`). No toca las cuentas. |
| **Existe (`InProgress`)** | `LockedUntil < UTCNow` (Crash previo del servidor) | `201 Created` | Reclama atómicamente el lock expirado mediante `ExecuteUpdateAsync` (CAS sobre `LockedUntil`) y ejecuta la transferencia; cualquier competidor concurrente recibe `409 Conflict`. |
| **Existe (`Completed`)** | Mismo `RequestHash` (normalizado en monto, moneda y referencia) | `201 Created` (`Idempotent-Replayed: true`) | **Short-circuit:** Devuelve instantáneamente el `ResponsePayload` y el `StatusCode` (`201`) almacenados junto con el header `Idempotent-Replayed: true`, sin tocar cuentas ni ejecutar lógica de negocio. |
| **Existe (`InProgress` o `Completed`)** | **Diferente `RequestHash`** | `422 Unprocessable Entity` | Rechaza la petición (`IDEMPOTENCY_PAYLOAD_MISMATCH`) por reutilización inválida de una misma llave con parámetros distintos. |
| **No existe** | Fallo de regla de negocio (ej. Saldo Insuficiente, moneda distinta o cuentas iguales) | `422 Unprocessable Entity` | **Política de liberación:** elimina el lock `InProgress` sin guardar estado `Completed`, permitiendo al cliente reintentar con la misma llave tras corregir la condición (ej. recargar saldo). |
| **No existe** | Contención extrema tras agotar reintentos (`HIGH_CONTENTION`) o timeout de Polly (`TRANSFER_TIMEOUT`) | `503 Service Unavailable` | Hace rollback y libera el registro `InProgress` (con `CancellationToken.None`) para permitir que el cliente reintente de forma segura con la misma `Idempotency-Key`. |

---

## Alcance y Limitaciones

Este servicio está acotado intencionalmente al núcleo transaccional de idempotencia y control de concurrencia. Las siguientes limitaciones quedan fuera del alcance actual y se documentan de forma explícita:

- **Sin autenticación ni control de propiedad de cuentas:** los endpoints no validan identidad (JWT/OAuth) ni verifican que el caller sea titular de `SourceAccountId`.
- **Sin claves foráneas físicas:** las relaciones en `Transfers` y `LedgerEntries` están indexadas en la migración inicial, pero no tienen constraints `FOREIGN KEY` físicas en `WalletDbContext`.
- **Sin purga automática de llaves de idempotencia:** los registros `Completed` en `IdempotencyRecords` no se eliminan automáticamente; en producción convendría un proceso de retención/limpieza (ej. purgar registros mayores a 24–72 h).
- **Contención extrema en una misma cuenta (`503`):** bajo picos agresivos sobre el mismo par de cuentas, algunas peticiones pueden agotar los 5 reintentos de Polly y responder `503 Service Unavailable` (`HIGH_CONTENTION`) para que el cliente reintente con la misma llave. Esto es reproducible con `dotnet test --filter Category=Stress --logger "console;verbosity=detailed"` (en una corrida local de referencia con 50 hilos simultáneos se obtuvieron **45 respuestas `201 Created` y 5 respuestas `503`**, cero errores `500` y saldo final 100% consistente; la proporción exacta varía en cada ejecución según el hardware y el *jitter* de Polly).
- **Invariante entre timeout de Polly y TTL del lock:** el timeout total de Polly (**10 s**) debe mantenerse estrictamente menor que la duración del lock de idempotencia (**30 s**). Esta invariante reduce drásticamente la ventana de que un worker lento siga ejecutándose después de que otro reintento reclame el lock expirado.
- **`ReleaseLockAsync` sin token de propiedad (*fencing token*):** la liberación del lock elimina el registro `InProgress` por `IdempotencyKey` sin verificar un identificador de propietario del lock. Añadir un *fencing token* queda planteado como mejora de fase 2.

---

## Stack Tecnológico

- **Arquitectura:** Vertical Slice Architecture (organizado por *Features* de negocio, alta cohesión y bajo acoplamiento)
- **Runtime & Framework:** .NET 8 (ASP.NET Core Minimal APIs)
- **Base de Datos & ORM:** SQL Server 2022 (en Docker) + Entity Framework Core 8 (`rowversion` nativo, `ExecuteUpdateAsync`/`ExecuteDeleteAsync` y manejo de errores SQL `2627`/`2601`/`1205`)
- **Resiliencia:** `Microsoft.Extensions.Resilience` / **Polly v8** (Timeout + Retry Pipeline con *Exponential Backoff + Jitter* para `DbUpdateConcurrencyException` y deadlocks SQL `1205`)
- **Validación & Errores:** Validación explícita de entrada en endpoints Minimal API (`400`) + invariantes de dominio (`DomainException`) con respuestas JSON estructuradas (`{ ErrorCode, Error }`)
- **Testing:** `xUnit` + `WebApplicationFactory<Program>` (`Microsoft.AspNetCore.Mvc.Testing`) con pruebas de concurrencia real lanzando múltiples hilos paralelos (`Task.WhenAll`) contra SQL Server

---

## Ejecución y Pruebas de Estrés

### Requisitos Previos
- [.NET 9 SDK (9.0.200 o superior)](https://dotnet.microsoft.com/download/dotnet/9.0) + Runtime de [.NET 8](https://dotnet.microsoft.com/download/dotnet/8.0) *(el target framework del proyecto sigue siendo `net8.0`; se requiere el CLI de .NET 9.0.200+ para soportar la solución `AtomicWallet.slnx`)*
- [Docker Desktop](https://www.docker.com/products/docker-desktop/) (para levantar la instancia de SQL Server 2022)

### Comandos Rápidos

```bash
# 1. Crear archivo .env local a partir de la plantilla (ignorado por Git)
cp .env.example .env

# 2. Levantar SQL Server 2022 en Docker (lee MSSQL_SA_PASSWORD desde .env)
docker compose up -d

# 3. Configurar la cadena de conexión (elige una opción):
# Opción A (Recomendada, persiste entre terminales e IDEs como Rider/VS):
dotnet user-secrets init --project src/AtomicWallet.Api
dotnet user-secrets set "ConnectionStrings:WalletDb" "Server=localhost,1433;Database=AtomicWalletDb;User Id=sa;Password=<tu-password>;TrustServerCertificate=True;" --project src/AtomicWallet.Api
# Opción B (Solo para la sesión actual de terminal):
#   Bash:       export $(grep -v '^#' .env | xargs)
#   PowerShell: $env:ConnectionStrings__WalletDb = "Server=localhost,1433;Database=AtomicWalletDb;User Id=sa;Password=<tu-password>;TrustServerCertificate=True;"

# 4. Instalar la herramienta CLI de EF Core (solo la primera vez)
dotnet tool install --global dotnet-ef

# 5. Compilar y aplicar migraciones
dotnet build
dotnet ef database update --project src/AtomicWallet.Api

# 6. Ejecutar la suite de pruebas (aplica migraciones automáticamente)
dotnet test --logger "console;verbosity=detailed"

# (Opcional) Ejecutar solo la prueba de estrés de 50 hilos simultáneos
dotnet test --filter Category=Stress --logger "console;verbosity=detailed"

# 7. Iniciar la API
dotnet run --project src/AtomicWallet.Api
```

### Ejemplo de Petición Idempotente

```http
POST /api/v1/transfers HTTP/1.1
Host: localhost:5000
Content-Type: application/json
Idempotency-Key: 8f14e45f-ceea-467a-a824-5c34168417f8

{
  "sourceAccountId": "11111111-1111-1111-1111-111111111111",
  "destinationAccountId": "22222222-2222-2222-2222-222222222222",
  "amount": 150.00,
  "currency": "USD",
  "reference": "Pago de factura #4092"
}
```
