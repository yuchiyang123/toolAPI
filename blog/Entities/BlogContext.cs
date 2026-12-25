using blog.Entities._8bit;
using blog.Entities.Blog;
using blog.Entities.Flows;
using blog.Entities.Judge;
using blog.Entities.Recipes;
using blog.Entities.User;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace blog.Entities
{
    public class BlogContext(DbContextOptions<BlogContext> options) : DbContext(options)
    {
        public DbSet<Users> Users { get; set; }
        public DbSet<Posts> Posts { get; set; }
        public DbSet<PostsChangeRecord> PostsChangeRecords { get; set; }
        public DbSet<PostsTagMapping> PostsTagsMapping { get; set; }
        public DbSet<PostsTag> PostsTags { get; set; }
        public DbSet<PostsSummary> PostsSummaries { get; set; }
        public DbSet<Files> Files { get; set; }

        #region 食譜
        public DbSet<Recipe> Recipe { get; set; }
        public DbSet<RecipeDetail> RecipeDetails { get; set; }
        public DbSet<RecipeDetailMapping> RecipeDetailsMapping { get; set; }
        public DbSet<RecipeIngredients> RecipeIngredients { get; set; }
        public DbSet<RecipeIngredientsMapping> RecipeIngredientsMappings { get; set; }
        public DbSet<RecipeIngredientsDetail> RecipeIngredientsDetails { get; set; }
        public DbSet<RecipeIngredientsDetailMapping> RecipeIngredientsDetailMappings { get; set; }
        public DbSet<RecipeStep> RecipeSteps { get; set; }
        public DbSet<RecipeStepMapping> RecipeStepMappings { get; set; }
        public DbSet<RecipeTag> RecipeTags { get; set; }
        public DbSet<RecipeTagMapping> RecipeTagMappings { get; set; }
        public DbSet<RecipeFileMapping> RecipeFileMappings { get; set; }
        #endregion

        #region 流程
        public DbSet<Flow> Flows { get; set; }
        public DbSet<FlowVersion> FlowVersions { get; set; }
        public DbSet<FlowNode> FlowNodes { get; set; }
        public DbSet<FlowEdge> FlowEdges { get; set; }
        public DbSet<FlowRule> FlowRules { get; set; }
        #endregion

        #region 8bit
        public DbSet<Sequencer> Sequencers { get; set; }
        public DbSet<Track> Tracks { get; set; }
        public DbSet<Step> Steps { get; set; }
        #endregion

        #region Judge
        public DbSet<Submission> Submissions { get; set; }
        public DbSet<SubmissionResult> SubmissionResults { get; set; }
        public DbSet<Function> Functions { get; set; }
        public DbSet<Problem> Problems { get; set; }
        public DbSet<ProblemSignature> ProblemSignatures { get; set; }
        public DbSet<ProblemTags> ProblemTags { get; set; }
        public DbSet<ProblemParameters> ProblemParameters { get; set; }
        public DbSet<ProblemReturnType> ProblemReturnTypes { get; set; }
        #endregion

        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<Users>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.UserName).HasMaxLength(100).IsRequired();
                entity.Property(x => x.PasswordHash).HasMaxLength(256).IsRequired();
                entity.Property(x => x.LogInDate).HasDefaultValueSql("GETDATE()");
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
            });

            builder.Entity<Posts>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Title).HasMaxLength(100).IsRequired();
                entity.Property(x => x.Content).IsRequired();
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
                entity.Property(x => x.View).HasDefaultValue(0).IsRequired();

                entity
                    .HasOne(e => e.User)
                    .WithMany(e => e.Posts)
                    .HasForeignKey(e => e.CreateUserId)
                    .HasPrincipalKey(e => e.Id);
            });

            builder.Entity<PostsChangeRecord>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");

                entity
                    .HasOne(e => e.Users)
                    .WithMany(e => e.PostsChangeRecords)
                    .HasForeignKey(e => e.CreateUserId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .HasOne(e => e.Posts)
                    .WithMany(e => e.PostsChangeRecords)
                    .HasForeignKey(e => e.FK_PostsId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<PostsSummary>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Summary).IsRequired();
                entity.Property(x => x.ContentHash).HasMaxLength(64).IsRequired();
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
                entity.Property(x => x.UpdateDate).HasDefaultValueSql("GETDATE()");
                entity.HasIndex(x => x.FK_PostsId).IsUnique();

                entity
                    .HasOne(e => e.Posts)
                    .WithOne(e => e.PostsSummary)
                    .HasForeignKey<PostsSummary>(e => e.FK_PostsId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<PostsTagMapping>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity
                    .HasOne(e => e.Posts)
                    .WithMany(e => e.PostsTagsMapping)
                    .HasForeignKey(e => e.FK_PostsId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
                entity
                    .HasOne(e => e.PostsTag)
                    .WithMany(e => e.PostsTagMapping)
                    .HasForeignKey(e => e.FK_TagId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<PostsTag>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Tag).HasMaxLength(50).IsRequired();
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
            });

            builder.Entity<Files>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.FileName).IsRequired();
                entity.Property(x => x.Path).IsRequired();
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
            });

            #region 食譜
            builder.Entity<Recipe>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.RecipeName).HasMaxLength(100).IsRequired();
                entity.Property(x => x.Amount).IsRequired();
                entity.Property(x => x.CookingTime).IsRequired();
                entity.Property(x => x.Complexity).IsRequired();
                entity.Property(x => x.Description).HasMaxLength(500);
                entity.Property(x => x.UpdateDate).HasDefaultValueSql("GETDATE()");
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
            });

            builder.Entity<RecipeDetail>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Content).IsRequired();
            });

            builder.Entity<RecipeDetailMapping>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.RecipeId).IsRequired();
                entity.Property(x => x.RecipeDetailId).IsRequired();

                entity
                    .HasOne(e => e.Recipe)
                    .WithOne(e => e.RecipeDetailMappings)
                    .HasForeignKey<RecipeDetailMapping>(e => e.RecipeId)
                    .HasPrincipalKey<Recipe>(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<RecipeIngredients>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.IngredientsGroupName).HasMaxLength(200).IsRequired();
            });

            builder.Entity<RecipeIngredientsMapping>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.RecipeId).IsRequired();
                entity.Property(x => x.RecipeIngredientsId).IsRequired();

                entity
                    .HasOne(e => e.Recipe)
                    .WithMany(e => e.RecipeIngredientsMappings)
                    .HasForeignKey(e => e.RecipeId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
                entity
                    .HasOne(e => e.RecipeIngredients)
                    .WithMany(e => e.RecipeIngredientsMappings)
                    .HasForeignKey(e => e.RecipeIngredientsId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<RecipeIngredientsDetail>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.IngredientsName).HasMaxLength(50).IsRequired();
                entity.Property(x => x.Amount).HasMaxLength(20).IsRequired();
            });

            builder.Entity<RecipeIngredientsDetailMapping>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.RecipeIngredientId).IsRequired();
                entity.Property(x => x.RecipeIngredientDetailId).IsRequired();

                entity
                    .HasOne(e => e.RecipeIngredient)
                    .WithMany(e => e.RecipeIngredientsDetailMappings)
                    .HasForeignKey(e => e.RecipeIngredientId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
                entity
                    .HasOne(e => e.RecipeIngredientsDetail)
                    .WithMany(e => e.RecipeIngredientsDetailMappings)
                    .HasForeignKey(e => e.RecipeIngredientDetailId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<RecipeStep>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Step).IsRequired();
                entity.Property(x => x.Description).HasMaxLength(1500).IsRequired();
            });

            builder.Entity<RecipeStepMapping>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.RecipeId).IsRequired();
                entity.Property(x => x.RecipeStepId).IsRequired();

                entity
                    .HasOne(e => e.RecipeStep)
                    .WithMany(e => e.RecipeStepMappings)
                    .HasForeignKey(e => e.RecipeStepId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
                entity
                    .HasOne(e => e.Recipe)
                    .WithMany(e => e.RecipeStepMappings)
                    .HasForeignKey(e => e.RecipeId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<RecipeTag>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Tag).HasMaxLength(50).IsRequired();
            });

            builder.Entity<RecipeTagMapping>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.RecipeId).IsRequired();
                entity.Property(x => x.RecipeTagId).IsRequired();

                entity
                    .HasOne(e => e.RecipeTag)
                    .WithMany(e => e.RecipeTagMappings)
                    .HasForeignKey(e => e.RecipeTagId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
                entity
                    .HasOne(e => e.Recipe)
                    .WithMany(e => e.RecipeTagMappings)
                    .HasForeignKey(e => e.RecipeId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<RecipeFileMapping>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.RecipeId).IsRequired();
                entity.Property(x => x.FileId).IsRequired();

                entity
                    .HasOne(e => e.Recipe)
                    .WithOne(e => e.RecipeFileMappings)
                    .HasForeignKey<RecipeFileMapping>(e => e.RecipeId)
                    .HasPrincipalKey<Recipe>(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
                entity
                    .HasOne(e => e.Files)
                    .WithOne(e => e.RecipeFileMapping)
                    .HasForeignKey<RecipeFileMapping>(e => e.FileId)
                    .HasPrincipalKey<Files>(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });
            #endregion

            #region 流程
            // datetime2 不帶時區，讀出來要標明是 UTC，JSON 才會帶 Z、瀏覽器才會換成當地時間
            var utcDate = new ValueConverter<DateTime, DateTime>(
                v => v,
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc)
            );
            builder.Entity<Flow>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity
                    .HasMany(e => e.FlowVersion)
                    .WithOne(e => e.Flows)
                    .HasForeignKey(e => e.FlowId);
                entity
                    .HasOne(e => e.UpdateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.UpdateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .HasOne(e => e.CreateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.CreateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .Property(x => x.CreateDate)
                    .HasDefaultValueSql("GETDATE()")
                    .HasConversion(utcDate);
                entity
                    .Property(x => x.UpdateDate)
                    .HasDefaultValueSql("GETDATE()")
                    .HasConversion(utcDate);
            });

            builder.Entity<FlowVersion>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity
                    .HasMany(e => e.FlowNodes)
                    .WithOne(e => e.FlowVersion)
                    .HasForeignKey(e => e.FlowVersionId);
                entity
                    .HasMany(e => e.FlowEdges)
                    .WithOne(e => e.FlowVersion)
                    .HasForeignKey(e => e.FlowVersionId);
                entity
                    .HasOne(e => e.UpdateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.UpdateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .HasOne(e => e.CreateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.CreateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .Property(x => x.CreateDate)
                    .HasDefaultValueSql("GETDATE()")
                    .HasConversion(utcDate);
                entity
                    .Property(x => x.UpdateDate)
                    .HasDefaultValueSql("GETDATE()")
                    .HasConversion(utcDate);
            });

            builder.Entity<FlowNode>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).ValueGeneratedOnAdd();
                entity
                    .HasMany(e => e.FlowRules)
                    .WithOne(e => e.FlowNode)
                    .HasForeignKey(e => e.FlowNodeId);
                entity
                    .HasOne(e => e.UpdateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.UpdateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .HasOne(e => e.CreateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.CreateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
                entity.Property(x => x.UpdateDate).HasDefaultValueSql("GETDATE()");
            });

            builder.Entity<FlowRule>(entity =>
            {
                entity.HasKey(e => e.Id);
            });

            builder.Entity<FlowEdge>(entity =>
            {
                entity.HasKey(e => e.Id);
                entity
                    .HasOne(e => e.FlowSourceNode)
                    .WithMany()
                    .HasForeignKey(e => e.SourceNodeId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity
                    .HasOne(e => e.FlowTargetNode)
                    .WithMany()
                    .HasForeignKey(e => e.TargetNodeId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity
                    .HasOne(e => e.UpdateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.UpdateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .HasOne(e => e.CreateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.CreateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
                entity.Property(x => x.UpdateDate).HasDefaultValueSql("GETDATE()");
            });
            #endregion

            #region 8Bit
            builder.Entity<Sequencer>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Name).HasMaxLength(20).IsRequired();
                entity.Property(x => x.Bpm).HasMaxLength(3).IsRequired();
                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
                entity.Property(x => x.UpdateDate).HasDefaultValueSql("GETDATE()");

                entity
                    .HasOne(e => e.UpdateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.UpdateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .HasOne(e => e.CreateUsers)
                    .WithMany()
                    .HasForeignKey(e => e.CreateUser)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
            });

            builder.Entity<Track>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.TrackSeq).HasMaxLength(1).IsRequired();

                entity
                    .HasOne(e => e.Sequencer)
                    .WithMany(e => e.Tracks)
                    .HasPrincipalKey(e => e.Id)
                    .HasForeignKey(e => e.SequencerId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<Step>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.StepSeq).HasMaxLength(1).IsRequired();
                entity.Property(x => x.IsOn).HasDefaultValue(false).IsRequired();
                entity.Property(x => x.Hz).HasColumnType("decimal(5,2)").IsRequired(false);

                entity
                    .HasOne(e => e.Track)
                    .WithMany(e => e.Step)
                    .HasPrincipalKey(e => e.Id)
                    .HasForeignKey(e => e.TrackId)
                    .OnDelete(DeleteBehavior.Cascade);
            });
            #endregion

            #region Judge
            builder.Entity<Problem>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ProblemName).HasMaxLength(100).IsRequired();
                entity.Property(x => x.Description).IsRequired();

                entity.Property(x => x.CreateDate).HasDefaultValueSql("GETDATE()");
                entity.Property(x => x.UpdateDate).HasDefaultValueSql("GETDATE()");
            });

            builder.Entity<Function>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Input).IsRequired();
                entity.Property(x => x.Expected).IsRequired();

                entity
                    .HasOne(e => e.Problem)
                    .WithMany(e => e.Functions)
                    .HasForeignKey(e => e.ProblemId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<Submission>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Code).IsRequired();
                entity.Property(x => x.SubmittedAt).HasDefaultValueSql("GETDATE()");
                entity
                    .HasOne(e => e.Users)
                    .WithMany(e => e.Submissions)
                    .HasForeignKey(e => e.UserId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.NoAction);
                entity
                    .HasOne(e => e.Problem)
                    .WithMany(e => e.Submissions)
                    .HasForeignKey(e => e.ProblemId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<SubmissionResult>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.ActualOutput).IsRequired();

                entity
                    .HasOne(e => e.Submission)
                    .WithMany(e => e.SubmissionResults)
                    .HasForeignKey(e => e.SubmissionId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<ProblemSignature>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.FunctionName).HasMaxLength(300).IsRequired();

                entity
                    .HasOne(e => e.Problem)
                    .WithMany(e => e.ProblemSignatures)
                    .HasForeignKey(e => e.ProblemId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<ProblemTags>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Name).HasMaxLength(50).IsRequired();

                entity
                    .HasOne(e => e.Problem)
                    .WithMany(e => e.ProblemTags)
                    .HasForeignKey(e => e.ProblemId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<ProblemParameters>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.Type).HasMaxLength(50).IsRequired();
                entity.Property(x => x.ParameterName).HasMaxLength(100).IsRequired();

                entity
                    .HasOne(e => e.ProblemSignature)
                    .WithMany(e => e.ProblemParameters)
                    .HasForeignKey(e => e.SignatureId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<ProblemReturnType>(entity =>
            {
                entity.HasKey(x => x.Id);

                entity.Property(x => x.ReturnName).HasMaxLength(100).IsRequired();
                entity.Property(x => x.ReturnType).HasMaxLength(50).IsRequired();

                entity
                    .HasOne(e => e.ProblemSignature)
                    .WithMany(e => e.ProblemReturnTypes)
                    .HasForeignKey(e => e.SignatureId)
                    .HasPrincipalKey(e => e.Id)
                    .OnDelete(DeleteBehavior.Cascade);
            });
            #endregion
        }
    }
}
