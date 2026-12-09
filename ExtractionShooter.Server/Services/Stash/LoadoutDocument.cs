using Amazon.DynamoDBv2.DataModel;

namespace ExtractionShooter.Server.Services.Stash;

[DynamoDBTable("loadouts")]
public class LoadoutDocument
{
    [DynamoDBHashKey]
    public required string UserId { get; set; }
    
    [DynamoDBProperty]
    public Dictionary<LoadoutSlotType, string> EquippedItemIdsBySlotType { get; set; } = new();
}