# Beehive with Docker Compose

This sample runs Beehive on one machine, with the services it needs, on the private network of the
Compose project:

| Service | Image | Content |
|---------|-------|---------|
| `beehive` | `etherna/beehive:v0.4` | Beehive, on port 1633 |
| `mongo` | `mongo:8.0` | MongoDB as a single-member replica set, holding the application and the Hangfire databases |
| `elasticsearch` | `elasticsearch:9.6.0` | A single-node Elasticsearch without security, receiving the logs |

## Run it

```bash
docker compose up -d
```

Beehive starts once MongoDB is the primary of its replica set and Elasticsearch answers. Its port is
published on this machine only, at <http://localhost:1633>:

- `/`: the landing page, with the links to the dashboards
- `/scalar`: the API reference
- `/admin/hangfire`: the background jobs

Beehive starts with no Bee node. Register yours, at a URL the `beehive` container reaches:

```bash
curl -X POST http://localhost:1633/nodes \
  -H 'Content-Type: application/json' \
  -d '{"connectionString":"http://bee-node-1:1633/","enableBatchCreation":true}'
```

## Configuration

The compose file sets what Beehive needs to start: `ASPNETCORE_ENVIRONMENT`,
`ConnectionStrings__BeehiveDb`, `ConnectionStrings__HangfireDb` and `Elastic__Urls__0`. Every other
setting is on the [Configuration](https://github.com/Etherna/beehive/wiki/Configuration) page of the wiki.

To send the logs to your own cluster, set `Elastic__Urls__0` (with `Elastic__Username` and
`Elastic__Password` for a secured one) and remove the `elasticsearch` service, its volume and its entry
in the `depends_on` of `beehive`.

> **Warning**: Beehive authenticates nobody: whoever reaches its port uses the management API and the
> dashboards. Don't publish it on a network interface, see
> [Security](https://github.com/Etherna/beehive/wiki/Security).

## Stop it

```bash
docker compose down      # the volumes stay
docker compose down -v   # the databases and the logs are deleted too
```

MongoDB 8.0 doesn't open the `mongo-db` volume of a sample that ran MongoDB 5.0: the `mongo` service
never gets healthy and its log says `Wrong mongod version`. Run `docker compose down -v` to start from
empty databases.
