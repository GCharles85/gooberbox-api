using GooberBox.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace GooberBox.Api.Data;

// Points at the SAME MySQL database the legacy PHP app uses (the shared integration point).
public class GooberBoxDbContext : DbContext
{
    public GooberBoxDbContext(DbContextOptions<GooberBoxDbContext> options) : base(options) { }

    public DbSet<User> Users => Set<User>();
    public DbSet<Item> Items => Set<Item>();
    public DbSet<UserLike> UserLikes => Set<UserLike>();
    public DbSet<SavedItem> SavedItems => Set<SavedItem>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Reply> Replies => Set<Reply>();
    public DbSet<UserFollow> UserFollows => Set<UserFollow>();
    public DbSet<UserRelationship> UserRelationships => Set<UserRelationship>();
}
