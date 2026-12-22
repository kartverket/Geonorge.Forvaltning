using GeoJSON.Text.Feature;
using GeoJSON.Text.Geometry;
using Geonorge.Forvaltning.HttpClients;
using Geonorge.Forvaltning.Models.Api.Analysis;
using Geonorge.Forvaltning.Models.Api.User;
using Geonorge.Forvaltning.Models.Entity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using System.Globalization;
using System.Text;
using System.Dynamic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Geonorge.Forvaltning.Services;

public class AnalysisService(
    ApplicationContext context,
    NpgsqlConnection connection,
    IRouteSearchHttpClient routeSearchHttpClient,
    IAuthService authService,
    IOptions<AnalysisSettings> options,
    IOptions<DbConfiguration> dbOptions) : IAnalysisService
{

    public async Task<FeatureCollection> AnalyzeAsync(AnalysisPayload payload)
    {
        var user = await authService.GetUserFromSupabaseAsync() ??
            throw new UnauthorizedAccessException("Manglende eller feil autorisering");

        if (!CanAnalyze(payload, user))
            throw new AuthorizationException("Brukeren er ikke autorisert");

        var start = await GetStartAsync(payload);
        var startPoint = (Point)start.Geometry;

        var features = new List<Feature> { start };
        var destinations = await GetDestinationsAsync(payload, startPoint);

        var tasks = destinations
            .Select(feature =>
            {
                var id = (dynamic)feature.Properties["id"];
                var destinationId = (int)id.Value;
                var destination = (Point)feature.Geometry;

                return routeSearchHttpClient.SearchAsync(startPoint, destination, destinationId);
            });

        var routes = await Task.WhenAll(tasks);

        features.AddRange(destinations);
        features.AddRange(routes);

        return new FeatureCollection(features);
    }

    public async Task<List<int>> GetAnalysableDatasetIdsAsync(int datasetId)
    {
        var user = await authService.GetUserFromSupabaseAsync() ??
            throw new Exception();

        return options.Value.Datasets
            .Where(dataset => dataset.Id == datasetId &&
                dataset.Organizations.Contains(user.OrganizationNumber))
            .Select(dataset => dataset.AnalysisDatasetId)
            .ToList();
    }

    private async Task<Feature> GetStartAsync(AnalysisPayload payload)
    {
        var propertiesMetadata = await GetPropertiesMetadataAsync(payload.DatasetId);
        
        var sql = @$"
            SELECT row_to_json(row) FROM (
                SELECT * FROM public.t_{payload.DatasetId} WHERE id = @id
            ) AS row;
        ";

        connection.Open();

        await using var command = new NpgsqlCommand();
        command.Connection = connection;
        command.CommandText = sql;
        command.Parameters.AddWithValue("@id", payload.ObjectId);

        await using var reader = await command.ExecuteReaderAsync();
        Feature feature = null;

        if (reader.HasRows)
        {
            await reader.ReadAsync();
            using var document = await reader.GetFieldValueAsync<JsonDocument>(0);
            feature = MapFeature(document, propertiesMetadata, "start");
        }

        connection.Close();

        return feature;
    }

    private async Task<List<Feature>> GetDestinationsAsync(AnalysisPayload payload, Point startPoint)
    {
        var propertiesMetadata = await GetPropertiesMetadataAsync(payload.TargetDatasetId);

        await using var command = new NpgsqlCommand();
        command.CommandText = CreateDestinationsSql(payload, startPoint, propertiesMetadata, command);

        connection.Open();
        command.Connection = connection;

        await using var reader = await command.ExecuteReaderAsync();
        var features = new List<Feature>();

        while (await reader.ReadAsync())
        {
            using var document = await reader.GetFieldValueAsync<JsonDocument>(0);
            var feature = MapFeature(document, propertiesMetadata, "destination");

            features.Add(feature);
        }

        connection.Close();

        return features;
    }

    private bool CanAnalyze(AnalysisPayload payload, User user)
    {
        return options.Value.Datasets
            .Any(dataset => dataset.Id == payload.DatasetId &&
                dataset.AnalysisDatasetId == payload.TargetDatasetId &&
                dataset.Organizations.Contains(user.OrganizationNumber));
    }

    private async Task<Dictionary<string, ForvaltningsObjektPropertiesMetadata>> GetPropertiesMetadataAsync(int datasetId)
    {
        var propertiesMetadata = await context.ForvaltningsObjektPropertiesMetadata
            .Where(metadata => metadata.ForvaltningsObjektMetadataId == datasetId)
            .AsNoTracking()
            .ToDictionaryAsync(metadata => metadata.ColumnName, metadata => metadata);

        SqlIdentifiers.EnsureSafe(propertiesMetadata.Values);

        return propertiesMetadata;
    }

    private static string CreateDestinationsSql(
        AnalysisPayload payload,
        Point startPoint,
        Dictionary<string, ForvaltningsObjektPropertiesMetadata> propertiesMetadata,
        NpgsqlCommand command)
    {
        var coords = startPoint.Coordinates;
        var wkt = FormattableString.Invariant($"POINT ({coords.Longitude} {coords.Latitude})");

        command.Parameters.AddWithValue("@wkt", NpgsqlDbType.Text, wkt);
        command.Parameters.AddWithValue("@distance", payload.Distance * 1000);
        command.Parameters.AddWithValue("@count", payload.Count);

        var whereClauses = new StringBuilder();
        var index = 0;

        foreach (var filter in payload.Filters ?? [])
        {
            // Only known columns of the target dataset may be used in filters
            if (filter.Property == null || !propertiesMetadata.TryGetValue(filter.Property, out var metadata))
                throw new ArgumentException("Ugyldig egenskap i filter");

            var column = SqlIdentifiers.EnsureColumnName(metadata.ColumnName);

            if (filter.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                whereClauses.Append($" AND {column} IS NULL");
                continue;
            }

            var parameterName = $"@filter{index++}";
            var dataType = ObjectService.GetSqlDataType(metadata.DataType);

            command.Parameters.AddWithValue(parameterName, dataType, ConvertFilterValue(filter.Value, dataType));
            whereClauses.Append($" AND {column} = {parameterName}");
        }

        return @$"
            SELECT row_to_json(row) FROM (
                SELECT public.t_{payload.TargetDatasetId}.*, ST_Distance(@wkt::geography, geometry) AS distance
                FROM public.t_{payload.TargetDatasetId}
                WHERE ST_DWithin(geometry, @wkt::geography, @distance){whereClauses}
                ORDER BY distance
                LIMIT @count
            ) AS row;
        ";
    }

    private static object ConvertFilterValue(JsonElement value, NpgsqlDbType dataType)
    {
        switch (dataType)
        {
            case NpgsqlDbType.Boolean:
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    return value.GetBoolean();
                if (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var boolValue))
                    return boolValue;
                break;

            case NpgsqlDbType.Numeric:
                if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
                    return number;
                if (value.ValueKind == JsonValueKind.String &&
                    decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedNumber))
                    return parsedNumber;
                break;

            case NpgsqlDbType.TimestampTz:
                if (value.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
                    return timestamp.UtcDateTime;
                break;

            default:
                if (value.ValueKind == JsonValueKind.String)
                    return value.GetString();
                if (value.ValueKind == JsonValueKind.Number)
                    return value.GetRawText();
                break;
        }

        throw new ArgumentException("Ugyldig verdi i filter");
    }

    private static Feature MapFeature(
        JsonDocument document, Dictionary<string, ForvaltningsObjektPropertiesMetadata> propertiesMetadata, string type)
    {
        var jsonObject = document.Deserialize<JsonObject>();
        var featureId = jsonObject["id"].GetValue<int>();

        var properties = new Dictionary<string, dynamic>()
        {
            { "id", CreateProperty("ID", null, featureId) }
        };

        jsonObject.AsEnumerable()
            .Where(kvp => propertiesMetadata.ContainsKey(kvp.Key))
            .ToList()
            .ForEach(kvp =>
            {
                if (propertiesMetadata.TryGetValue(kvp.Key, out var metadata))
                    properties.Add(kvp.Key, CreateProperty(metadata.Name, metadata.DataType, kvp.Value));
            });

        properties.Add("_type", type);

        var geometry = JsonSerializer.Deserialize<IGeometryObject>(jsonObject["geometry"]);

        return new Feature(geometry, properties);
    }

    private static dynamic CreateProperty(string name, string dataType, dynamic value)
    {
        dynamic property = new ExpandoObject();

        property.Name = name;
        property.DataType = dataType;
        property.Value = value;

        return property;
    }
}
