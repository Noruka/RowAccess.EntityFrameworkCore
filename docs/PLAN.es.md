# RowAccess (nombre provisional) — Plan y resultados del spike

Librería NuGet genérica de control de acceso por filas y columnas para EF Core, inspirada en los
"filtros de seguridad" de Navision. Misma consulta, resultado distinto según sujeto (usuario, rol o
app M2M) y contexto (tenant/empresa).

## 1. Diseño acordado

- **Tabla de acceso**: `(SubjectKey, ContextKey, Permission, Entity, RuleJson)`.
  - `SubjectKey`: `u:id`, `m:id` o `r:rol`.
  - `ContextKey`: tenant/empresa; `null` = cualquier contexto.
- **Reglas** (JSON estructurado, sin expresiones libres): `All`, `Values` (propiedad + lista, incluye PK),
  `Scope` (nombrado, relativo al sujeto, se resuelve como `EXISTS`). Cada regla puede llevar `DeniedColumns`.
- **Scopes y mapeo de entidades**: en código/config. **Asignaciones**: en la tabla.
- **Contexto** (definido por el integrador; antes "tenant"): `AND` duro sobre la propiedad atada con `BindContext(...)`. Varias reglas
  en un mismo contexto se combinan con `OR` (gana la menos restrictiva).
- **Gestión de asignaciones** (`IAccessGrantAdmin`): `GrantAsync` (añade, idempotente), `RevokeAsync` (por Id o por clave sujeto+contexto+permiso+entidad), `RevokeAllAsync` (baja de un sujeto) y `ReplaceAsync` (sustituye todo lo de una clave, atómico). Los cambios requieren recargar los grants del `AccessContext`.
- **API**: `db.Vacations.ApplyAccessFilter()`. Eventos `OnBeforeAccessFilter` / `OnAfterAccessFilter`.
- **Sin identidad / sin contexto**: `Deny` (por defecto), `Throw`, `Allow` o handler por entidad
  (`MissingDecision.Filter(predicado)` que va a SQL).
- **Columnas denegadas**: se omiten de las proyecciones (valor `default`, no llegan al SQL). En
  `Where`/`OrderBy`/joins lanzan `DeniedColumnException`. Entidad completa con columnas denegadas lanza
  y pide un `Select`. Nunca se descarta una condición en silencio.
- **Fail-closed**: leer una entidad protegida sin `ApplyAccessFilter()` lanza `UnguardedQueryException`;
  sin el interceptor registrado, EF no puede traducir los marcadores y falla.

## 2. Cómo funciona el spike

1. `ApplyAccessFilter` construye dinámicamente el `Where` (valores como `EF.Parameter`, para no
   contaminar la caché de consultas) y envuelve el `IQueryable` con un marcador `Guard(denied)`.
2. `AccessQueryInterceptor` (`IQueryExpressionInterceptor`) quita los marcadores al compilar, sustituye
   las columnas denegadas por `default` dentro de proyecciones y lanza en el resto de usos.
3. Las columnas denegadas viajan como **estructura** del árbol (`x => new object[]{x, x.Reason}`), no como
   constante: así forman parte de la clave de caché y el interceptor puede leerlas.

## 3. Resultados (SQLite en memoria, EF Core 10) — 22/22 tests en verde

Verificado:
- Scope de departamento, otra empresa para el mismo usuario, `All` dentro del tenant, `Values`, M2M con
  contexto `null`, sin grants → vacío.
- Sin identidad: Deny / Throw / Allow / filtro custom; sin contexto: Deny / Throw.
- **Caché**: Ana, Bea y Carl comparten **1 compilación**; una regla de forma distinta (`All`) añade otra.
  Las formas posibles están acotadas por los tipos de regla, no por el número de usuarios.
- **El interceptor se ejecuta solo al compilar** (1 invocación, 0 en las siguientes ejecuciones). Por eso
  todo lo que cambie el resultado del interceptor debe estar en la estructura del árbol (ya lo está).
- SQL de Ana: `EXISTS` con parámetros (`@Value1 = 'ana'`), sin `Reason`. SQL de RR. HH.: con `Reason`.
  Ningún marcador llega al SQL.
- Columna denegada en `Where`, `OrderBy`, `EF.Property` → excepción. Entidad completa → excepción.
- Eventos: predicado extra, bypass, y `After` informa decisión y columnas denegadas.

## 4. Navegaciones (resuelto; 32/32 tests en verde, 11 nuevos en NavigationTests.cs)

Antes, navegar desde una entidad permitida no aplicaba las reglas del destino (Ana leía el nombre de Bea con
`Select(v => v.Employee.Name)`). Ahora:

- `ApplyAccessFilter` calcula, para el usuario actual, el filtro y las columnas denegadas de **cada entidad protegida
  alcanzable por navegación** (modelo de EF: referencias, colecciones y skip navigations, sin ciclos) y los incrusta en el
  `Guard` como estructura (`Nav(x, n => filtro, n => new object[]{ n, n.Col })`). Valores con `EF.Parameter`.
- El interceptor reescribe solo lo que escribe el usuario:
  - referencia: `v.Employee.Name` → `filtro(v.Employee) ? v.Employee.Name : default` (SQL `CASE WHEN … THEN … END`). La
    fila origen se ve; los datos del destino no permitido salen a `default`. En `Where`/`OrderBy` igual: no hay oráculo.
  - colección: `e.Vacations` → `e.Vacations.Where(filtro)` (también `.Count`, `Count()`, `Any`, `Select` e `Include`
    filtrado automático).
  - columnas denegadas del destino: mismas reglas (default en proyección, excepción en filtros).
- No se reescribe dentro del filtro generado por la librería (marcador `Filter`): el scope `v => v.Employee.DepartmentId`
  sigue funcionando sin que le afecte la regla de Employee.
- Fail-closed: entidad protegida navegada entera (`new { v.Employee }`, `Include` de referencia) → `DeniedColumnException`;
  colección protegida proyectada sin `Select` o `ThenInclude` tras ella → `NotSupportedException`; navegación a entidad
  protegida desde una raíz no protegida → `UnguardedQueryException`.
- FK: `v.EmployeeId` es columna de Vacation y se ve; `v.Employee.Id` sale a default si no hay acceso.
- Si falta identidad/contexto con `Throw`, al navegar se deniega (no se lanza por adelantado).
- **Coste en caché**: la forma de la consulta incluye ahora las reglas de las entidades navegables. Sigue acotada por
  tipos de regla, pero es el producto de formas (raíz × destinos). Medido en tests.

## 4b. Hecho el 2026-11-29 (36/36 tests)

- Contexto genérico con `BindContext` y conversión `IParsable` (test con `Guid`).
- Nombre estable de entidad en grants, único (test de colisión entre namespaces).
- `Values` sin `EF.Parameter` (test: `IN (@…)`, sin JSON, misma compilación con valores distintos).

## 4c. Pendientes reordenados (estado 2026-11-29)

1. ~~Navegaciones~~ (§4).
2. ~~Acciones~~ (§4d).
3. ~~Varios contextos activos y matriz de combinaciones~~ (§4f).
4. ~~Reglas por campo + JSON Schema + validación al asignar~~ (§4g).
5. ~~Matriz de proveedores~~ (§4j): SQLite, PostgreSQL y MySQL verificados en local; SQL Server solo en CI (sin verificar).
6. ~~Pooling~~ (§4h).
7. ~~Include/GroupBy/Join/LeftJoin, `ThenInclude` tras colección protegida, `AutoInclude`~~ (§4i).
8. ~~Integración: `AddRowAccess()`, resolvers de contexto, caché de grants, `IgnoreAccessFilter()`~~ (§4k).
9. Columnas (aplazado): CASE por fila.

## 4d. Acciones (hecho; 44/44 tests)

- Permiso por acción: `.Read(...)`, `.Create(...)`, `.Update(...)`, `.Delete(...)` (`Permission(...)` = Read). La tabla de grants no
  cambia: cada grant apunta al permiso de una acción. Sin cambio, cada acción usa `{entidad}.{acción}` (ver §4m).
- `AccessSaveChangesInterceptor`: Added → regla de Create sobre la fila nueva; Modified → regla de Update sobre la fila
  guardada (consulta por clave) **y** sobre la nueva; Deleted → regla de Delete sobre la fila guardada. Las reglas con
  navegación (`v.Employee.DepartmentId`) se resuelven por FK en la BD; los scopes, como EXISTS en la BD.
- `OnWriteDenied` global o por entidad: `Throw` (por defecto) o `Skip` (descarta esa fila y guarda el resto).
- `ApplyAccessFilter(AccessAction.Update/Delete)` como origen de `ExecuteUpdate/ExecuteDelete`. Con el filtro de lectura,
  o leyendo con el de escritura → `AccessDeniedException`. `ExecuteUpdate` no puede tocar columnas de las que depende la
  regla de Update (no valida fila a fila): para eso, `SaveChanges`.
- Pendiente: ruta async realmente async; tests de concurrencia (la fila cambia entre la comprobación y el guardado: usar
  transacción o token de concurrencia).

## 4e. Objetivo futuro: filtro automático (opt-out) con `IgnoreAccessFilter()`

Vías viables, de menos a más riesgo:
1. **DbSets ya filtrados (API pública)**: `public IQueryable<Vacation> Vacations => Set<Vacation>().ApplyAccessFilter();` y
   `IgnoreAccessFilter()` como marcador que el interceptor acepta solo si el contexto lo autoriza (rol/bypass, auditado).
   Mantiene la semántica actual (navegaciones a default, fail-closed). Recomendada.
2. **Filtro global con nombre de EF10 (`HasQueryFilter("rowaccess", ...)`) de forma fija**: un predicado por entidad con todas
   las ramas posibles (All / Values / cada scope) activadas por parámetros del DbContext. EF lo aplica en todas partes
   (Include, lazy loading, navegaciones) y `IgnoreQueryFilters(["rowaccess"])` da el opt-out nativo. Riesgos: SQL con
   ramas muertas (planes peores), reglas `Values` limitadas a propiedades declaradas, y en navegaciones requeridas EF
   elimina la fila origen (INNER JOIN), contrario a la decisión de "destino a default". Merece un spike propio.
3. **Sustituir `IQueryCompiler`/`EntityQueryProvider`** para inyectar el filtro antes de la caché: control total, pero es
   API interna de EF y se rompe entre versiones. Descartada salvo necesidad.

## 4f. Varios contextos activos (hecho)

- `AccessContext.ContextKeys` (varios) además de `ContextKey`. El filtro es `OR` por contexto de (`contexto AND (regla1 OR regla2 ...)`):
  un grant de la empresa 1 nunca abre filas de la empresa 2. Grant con contexto `null` = vale en todos los contextos activos.
- Cada clave se valida con `ConvertKey` antes de cargar grants (una clave mal formada lanza aunque no haya grants).
- Matriz probada (`MultiContextTests`): mismo sujeto en dos contextos con reglas distintas, grant `null` + concreto,
  usuario + roles, leer sí / modificar no, escritura en un contexto activo pero sin permiso de esa acción.

## 4g. Reglas por campo, JSON Schema y validación (hecho)

- `AccessRule.ForFields(FieldCondition.Of("Prop", FieldOperator.X, valores...))`: operadores cerrados `Eq, Ne, In, NotIn,
  Between, Gt, Ge, Lt, Le, IsNull, IsNotNull`; condiciones de una regla en AND. Strings comparados con `string.Compare`
  (traducible). Valores capturados → parámetros SQL.
- `schema/access-rule.schema.json` (draft 2020-12) describe el JSON de la regla (camelCase, nulos omitidos).
- `AccessGrantValidator.Validate/EnsureValid`: entidad, permiso, scope, propiedad, aridad y conversión de cada valor al
  tipo de la propiedad. `EfAccessGrantAdmin` valida en `Grant` y `Replace` (si recibe `AccessOptions`). Test que valida
  el JSON real contra el schema con JsonSchema.Net.

## 4h. Pooling (hecho)

- `IPoolableAccessDbContext.SetAccessContext(...)` + `AccessDbContextFactory<TContext>` (scoped) sobre
  `IDbContextFactory` de `AddPooledDbContextFactory`: asigna el contexto de acceso al prestar y lo limpia al devolver
  (patrón "Managing state in pooled contexts" de Microsoft Learn). Test: dos préstamos seguidos no comparten usuario
  y la instancia reutilizada no ve filas del anterior.

## 4i. Formas de consulta (hecho)

- Join, GroupJoin, `LeftJoin`/`RightJoin` de EF10 y GroupBy: las navegaciones protegidas dentro de selectores y
  `resultSelector` se reescriben igual que en `Select`. Columnas denegadas en claves de join/agrupación → excepción.
- `Include(...).ThenInclude(...)` tras colección protegida: se reconstruye la cadena con el Include filtrado.
- `AutoInclude` de una navegación protegida → falla cerrado salvo `IgnoreAutoIncludes()` o `Include` explícito filtrado.
- Lazy loading sigue sin soporte (falla cerrado).

## 4j. Matriz de proveedores

| Proveedor | Paquete | Estado | Notas |
|---|---|---|---|
| SQLite | Microsoft.EntityFrameworkCore.Sqlite 10 | 64/64 | Referencia |
| PostgreSQL 16 | Npgsql.EntityFrameworkCore.PostgreSQL 10 | 64/64 (local) | Colecciones como `= ANY (@p)` (un parámetro array) |
| MySQL 8.0 | Microting.EntityFrameworkCore.MySql 10 (fork; Pomelo oficial no tiene EF10) | 64/64 (local) | `Values` se **inlinan** como constantes `IN (1, 3, 4)` → una compilación/plan por conjunto de valores; `ToQueryString()` muestra strings inline pero el comando real va parametrizado (comprobado en el log) |
| SQL Server | Microsoft.EntityFrameworkCore.SqlServer 10 | Solo CI | No se pudo instalar en el entorno del spike; workflow listo, **sin verificar** |

- `ROWACCESS_PROVIDER` (`sqlite|postgres|mysql|sqlserver`) + `ROWACCESS_PG/MYSQL/SQLSERVER` eligen proveedor; cada
  entorno crea y borra su propia BD. `.github/workflows/tests.yml` corre la matriz con contenedores de servicio.
- Las aserciones sobre SQL son conscientes del proveedor (`TestProvider.SqlBody()`).

## 4k. Integración ASP.NET Core y opt-out (hecho, proyecto `RowAccess.AspNetCore`)

- `services.AddRowAccess(options, r => r.SubjectFromClaims().ContextFromHeader("X-Company").RejectContextWithoutGrants()
  .UseEfGrantStore<AppDb>().CacheGrants(TimeSpan.FromMinutes(5)))`, `optionsBuilder.UseRowAccess(sp)` en el DbContext
  y `app.UseRowAccess()` (middleware que construye el `AccessContext` por petición).
- Resolvers de contexto: header (varios separados por coma), ruta, claim o función propia. `RejectContextWithoutGrants`
  → 403 si se pide un contexto en el que el sujeto no tiene grants.
- Caché de grants con `HybridCache`, etiquetada por sujeto; `CacheInvalidatingGrantAdmin` invalida al conceder/revocar.
- `IgnoreAccessFilter()`: solo si `AccessOptions.CanIgnoreAccessFilter(access, type)` lo permite; si no,
  `AccessDeniedException`. Se audita en el evento After con `Decision = "Ignored"`. Patrón recomendado de DbSet
  filtrado: `public IQueryable<Vacation> VisibleVacations => Set<Vacation>().ApplyAccessFilter();`.

## 4l. Puntos abiertos resueltos (2026-11-29, segunda ronda)

- **Escrituras async y por lotes**: `SavingChangesAsync` valida con consultas async. La comprobación de "fila guardada"
  hace una consulta por (tipo, acción) con `IN` de claves (lotes de 500; claves compuestas, una por fila). Las reglas con
  navegación y los scopes se evalúan en dos rondas (primero FK, luego subconsultas). Tests: `AsyncWriteTests`.
- **Concurrencia**: fuera de alcance (decisión del usuario). Si la fila cambia entre la comprobación y el UPDATE, lo
  resuelve la app con tokens de concurrencia o transacciones, como en cualquier escritura.
- **Filtro global con nombre de EF10**: descartado.
- **Rendimiento** (`benchmarks/RowAccess.Benchmarks`, SQLite, 20.000 filas, `--job short`):

  | Escenario | Media | Memoria |
  |---|---|---|
  | Escrito a mano: Values 10 | 1,25 ms | 86 KB |
  | RowAccess: Values 10 | 1,18 ms | 102 KB |
  | RowAccess: Values 1000 | 12,2 ms | 3,5 MB |
  | RowAccess: Scope (EXISTS) | 7,5 ms | 3,5 MB |
  | RowAccess: 100 grants (100 reglas OR) | 12,1 ms | 1,3 MB |

  Con la misma regla, RowAccess cuesta lo mismo que el filtro escrito a mano (+16 KB por consulta). Mejora posible: unir
  reglas `Values` sobre la misma propiedad en un solo `IN` (100 grants → 1 condición).
  `dotnet run -c Release -- cache` mide compilaciones con el meter `Microsoft.EntityFrameworkCore`: 200 usuarios con la
  misma forma de regla → 1 compilación; cambia solo con el número de reglas OR (1..5 reglas → 5 compilaciones).
- **MySQL**: el fork Microting inlina las colecciones si no se configura nada (EF10 las muestra como `?` en el log, pero
  van como literales). Con `UseParameterizedCollectionMode(ParameterTranslationMode.MultipleParameters)` van como
  parámetros (`IN (@Value11, ...)`), comprobado en el comando ejecutado. El modo `Parameter` (JSON) falla en el fork sin
  activar colecciones primitivas. Los tests usan MultipleParameters en MySQL.

- **Columnas con reglas distintas** (decidido 2026-11-29): si alguna regla activa (de cualquier contexto activo) oculta
  una columna, se oculta en toda la consulta (unión). Antes se intersecaban y era una fuga. CASE por fila descartado
  por tamaño de la consulta. Tests: `ColumnMergeTests`.

## 4m. Permisos por defecto (hecho 2026-11-29)

- `Entity<Order>("order", ...)` genera `order.read`, `order.create`, `order.update` y `order.delete`. Sin nombre, se usa
  `Type.Name` (`Order.read`). `.Read("x")`/`.Create("x")`/... solo cambian el nombre de ese permiso.
- Antes, una acción sin permiso configurado se denegaba siempre; ahora se deniega si nadie tiene grants de su permiso
  (sigue siendo fail-closed). Para cerrar una acción haya grants o no: `.Disable(AccessAction.Delete)` o `.ReadOnly()`.
  El validador rechaza grants de acciones desactivadas y renombrar una acción desactivada es error de configuración.
- `EntityAccessConfig.PermissionFor(acción)` / `EffectivePermissions` y `AccessOptions.GetConfigByName` (público) para
  listar permisos en una UI de administración. Tests: `DefaultPermissionTests`.

## 4n. Multi-tenant (BD por tenant) y jerarquías (hecho 2026-11-29)

- El tenant queda fuera de la librería: la app elige la BD; la tabla `AccessGrants` vive en cada BD de tenant.
- **Caché de grants por partición**: `CacheGrants(ttl, partition: sp => tenantId)`. Clave y etiquetas llevan la partición
  (escapada), así que un tenant no lee ni invalida la caché de otro. Si se configura y no se resuelve en la petición →
  excepción (nunca cae a una entrada compartida). Sin partición, dos tenants con el mismo sujeto compartían entrada
  (test que lo demuestra). Tests: `TenantCacheTests`.
- **Rutas con nombre**: `.Path("WorkCenterId", p => p.Employee.WorkCenterId)` permite reglas Values y Fields sobre un
  nivel superior de la jerarquía, con el mismo nombre que la propiedad directa de la entidad padre (un grant con la misma
  forma vale en Employee y en Payroll). Lecturas en SQL, escrituras por FK; el validador conoce rutas y tipos. Tests:
  `FieldPathTests`.
- Pooling con BD por tenant: la factoría de RowAccess solo asigna el contexto de acceso; la cadena de conexión del
  tenant la pone la app al prestar.

## 5. Riesgos abiertos

| Riesgo | Estado |
|---|---|
| SQL Server | Workflow de CI listo; pendiente de ejecutar con Docker |
| Dependencia del fork Microting para MySQL en EF10 | Riesgo de mantenimiento; vigilar Pomelo oficial |
| Lazy loading | Falla cerrado, sin soporte |
| Rendimiento con BD real y muchos grants | Medido solo en SQLite |

## 6. Fases propuestas

1. **Núcleo** (hecho en el spike): reglas, filtro, interceptor, eventos, comportamiento sin identidad.
2. **Fiabilidad** (hecho salvo SQL Server y concurrencia): navegaciones, `Include`/`Join`/`GroupBy`, pooling, MySQL y PostgreSQL.
3. **Integración** (hecho en spike): `AddRowAccess()`, middleware/resolvers de contexto (claim, header, ruta),
   validación del contexto contra los grants, caché de grants.
4. **Operación**: migración de la tabla, UI/API de administración de grants, auditoría, diagnóstico
   (`Explain()` de por qué una fila se ve o no).
5. **Publicación**: nombre definitivo (comprobar disponibilidad en NuGet), docs, CI, versionado.
