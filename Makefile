.PHONY: run cycle test build secrets-encrypt secrets-decrypt migrate ef-model

export ENV ?= dev

run:
	cd src/WellSpent.Api && dotnet run

cycle:
	dotnet run --project src/WellSpent.Jobs.CycleBudgets

build:
	dotnet build WellSpent.slnx -c Release

test:
	dotnet test WellSpent.slnx -c Release

secrets-encrypt:
	sops --encrypt --output .env.$(ENV).enc .env.$(ENV)

secrets-decrypt:
	sops --decrypt --output .env.$(ENV) .env.$(ENV).enc

migrate:
	dotnet run --project src/WellSpent.Migrator up $(ENV)

# Regenerate the compiled EF model after any entity or entity-configuration change. The test
# CompiledModel_MatchesTheModelBuiltFromTheEntityConfigurations fails until this has been run.
# Never connects to a database.
ef-model:
	rm -rf src/WellSpent.Infrastructure/Persistence/CompiledModel
	dotnet tool restore
	EF_MODEL_GEN=1 dotnet tool run dotnet-ef dbcontext optimize --project src/WellSpent.Infrastructure --output-dir Persistence/CompiledModel --namespace WellSpent.Infrastructure.Persistence.CompiledModel
