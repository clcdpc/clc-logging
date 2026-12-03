require 'open3'
require 'yaml'

publish = YAML.load_file('.github/workflows/build-test-publish.yaml').fetch('jobs').fetch('publish')
abort 'Publish must require tag creation' unless publish.fetch('if').split(' && ').include?('github.event.created')
steps = publish.fetch('steps')
login = steps.index { |step| step['uses'].to_s.start_with?('NuGet/login@') }
gate = 'bash scripts/check_release_tag.sh "$GITHUB_REF" "$GITHUB_SHA"'
abort 'Admission must run directly before NuGet login' unless login && login.positive? && steps[login - 1]['run'] == gate

push = steps.find { |step| step['name'] == 'Publish package to nuget.org' }
abort 'Expected a Bash publish step' unless push && push['shell'] == 'bash'
abort 'Publish must propagate failures' if publish['continue-on-error'] || push['continue-on-error']
command = push.fetch('run')
abort 'Publish must reject duplicates' if command.include?('--skip-duplicate')

env = {
  'PACKAGE_OUTPUT_DIR' => 'fixture packages',
  'PACKAGE_VERSION' => '1.2.3-BETA.1',
  'NUGET_API_KEY' => 'synthetic-key',
  'NUGET_SOURCE' => 'https://nuget.invalid/v3/index.json'
}
stub = <<~'BASH'
  PATH=/nonexistent
  dotnet() {
    [[ "$#" == 7 && "$*" == 'nuget push fixture packages/Clc.Logging.1.2.3-BETA.1.nupkg --api-key synthetic-key --source https://nuget.invalid/v3/index.json' ]] || return 64
    printf '%s\n' "$PUSH_OUTPUT" >&2
    return "$PUSH_STATUS"
  }
BASH
{ 0 => 'Package published', 1 => '409 Conflict: version already exists', 23 => 'Publication failed' }.each do |code, diagnostic|
  fixture = env.merge('PUSH_STATUS' => code.to_s, 'PUSH_OUTPUT' => diagnostic)
  output, status = Open3.capture2e(fixture, 'bash', '--noprofile', '--norc', '-e', '-o', 'pipefail', '-c', stub + command)
  abort "Expected push status #{code} and output #{diagnostic.inspect}, got #{status.exitstatus}: #{output}" unless
    status.exitstatus == code && output.include?(diagnostic)
end
puts 'Publish workflow gates and push results passed.'
