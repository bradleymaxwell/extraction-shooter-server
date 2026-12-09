using Amazon.DynamoDBv2.DataModel;

namespace ExtractionShooter.Server.Services.Stash;

[DynamoDBTable("stash_slots")]
public class StashSlotDocument
{
    [DynamoDBHashKey]
    public required string UserId { get; set; }
    
    [DynamoDBRangeKey]
    public int Slot { get; set; }
    
    [DynamoDBProperty]
    public string? ItemId { get; set; }
    
    [DynamoDBProperty]
    public int Quantity { get; set; }
    
    [DynamoDBProperty]
    public bool IsInsured { get; set; }
}