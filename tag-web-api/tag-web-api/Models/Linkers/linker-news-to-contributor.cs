// <copyright file="linker-news-to-contributor.cs" company="Twisted Artists Guild">
// Copyright © Twisted Artists Guild. All rights reserved
// </copyright>

namespace TAGWEBAPI.Models;

public class Linker_NewsToContributor
{
    public int Linker_NewsToContributorID { get; set; }
    public int NewsStoryID { get; set; }
    public string Role { get; set; } = "author";
    public string EntityType { get; set; } = LinkedEntityTypes.User;
    public int EntityID { get; set; }
    public int UserID { get; set; }
}
